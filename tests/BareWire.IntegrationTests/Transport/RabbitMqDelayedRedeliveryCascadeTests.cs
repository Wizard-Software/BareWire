using System.Diagnostics;
using System.Text;
using AwesomeAssertions;
using BareWire.Abstractions.Exceptions;
using BareWire.IntegrationTests.Outbox;
using RabbitMQ.Client;

namespace BareWire.IntegrationTests.Transport;

/// <summary>
/// End-to-end tests of the RabbitMQ TTL + dead-letter cascade of delayed redelivery on a real broker: every level,
/// the final dead-lettering with its diagnostic headers, the longest level the broker accepts and a simulated
/// dependency outage. Publication is always raw (see <see cref="RabbitMqDelayedRedeliveryHarness"/>).
/// </summary>
[Collection(RabbitMqDelayedRedeliveryIsolation.Name)]
[Trait("Category", "Integration")]
public sealed class RabbitMqDelayedRedeliveryCascadeTests(AspireFixture fixture)
{
    private static readonly TimeSpan TestTimeout = TimeSpan.FromSeconds(90);
    private static readonly TimeSpan WaitLimit = TimeSpan.FromSeconds(45);
    private static readonly TimeSpan MetricLimit = TimeSpan.FromSeconds(10);

    // The longest whole-second interval below the broker x-message-ttl limit of 2^32 - 1 ms.
    private static readonly TimeSpan LongestInterval = TimeSpan.FromSeconds(4_294_967);

    // One second above the limit: 4 294 968 000 ms > 4 294 967 295 ms.
    private static readonly TimeSpan AboveLimitInterval = TimeSpan.FromSeconds(4_294_968);

    [Fact]
    public async Task Cascade_WhenConsumerAlwaysFails_PassesEveryLevelThenDeadLettersWithDiagnosticHeaders()
    {
        using var cts = NewTestCts();
        await using var harness = new RabbitMqDelayedRedeliveryHarness(fixture);

        DrTopology topology = harness.NewTopology(
            "cascade", TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(3));
        var scenario = new DrScenario { ShouldFail = static _ => true };
        await using DrBus bus = await harness.StartBusAsync(topology, scenario, ct: cts.Token);

        await harness.PublishRawAsync(topology.SourceQueue, new DrPing("cascade-1", "k"), headers: null, cts.Token);

        bool deadLettered = await harness.WaitForCountAsync(topology.DeadLetterQueue, 1, WaitLimit, cts.Token);
        deadLettered.Should().BeTrue(because: "an exhausted message must end in the dead-letter queue");

        IReadOnlyList<DrDelivery> deliveries = scenario.Deliveries;
        deliveries.Select(d => d.RedeliveryCount).Should().Equal(0, 1, 2, 3);
        deliveries.Select(d => d.Id).Should().OnlyContain(id => id == "cascade-1");
        double[] gaps = [.. deliveries.Zip(deliveries.Skip(1), (a, b) => (b.At - a.At).TotalSeconds)];
        gaps[0].Should().BeGreaterThanOrEqualTo(0.9);
        gaps[1].Should().BeGreaterThanOrEqualTo(1.9);
        gaps[2].Should().BeGreaterThanOrEqualTo(2.9);

        BasicGetResult dead = await harness.GetAsync(topology.DeadLetterQueue, cts.Token)
            ?? throw new InvalidOperationException("The dead-letter queue reported a message but gave none.");
        IReadOnlyBasicProperties properties = dead.BasicProperties;
        properties.MessageId.Should().Be("cascade-1");
        properties.ContentType.Should().Be("application/json");
        properties.Type.Should().Be(nameof(DrPing));
        properties.DeliveryMode.Should().Be(DeliveryModes.Persistent);
        RabbitMqDelayedRedeliveryHarness.ReadHeader(properties, "BW-DelayedRedeliveryCount").Should().Be("3");
        RabbitMqDelayedRedeliveryHarness.ReadHeader(properties, "x-last-death-reason").Should().Be("rejected");
        RabbitMqDelayedRedeliveryHarness.ReadHeader(properties, "x-last-death-queue").Should().Be(topology.SourceQueue);
        DeathEntries(properties).Should().Contain(entry =>
                entry.Reason == "rejected" && entry.Queue == topology.SourceQueue,
            because: "the broker records the final reject of the source queue in x-death");

        (await harness.MessageCountAsync(topology.SourceQueue, cts.Token)).Should().Be(0u);
        foreach (string level in topology.LevelQueues)
        {
            (await harness.MessageCountAsync(level, cts.Token)).Should().Be(0u, because: "every copy returned to the source");
        }

        // The metrics are written after the broker events they describe, so they are awaited, bounded.
        (await bus.WaitForMetricAsync(DelayedRedeliveryMetricsRecorder.Scheduled, 3, MetricLimit, cts.Token))
            .Should().BeTrue();
        (await bus.WaitForMetricAsync(DelayedRedeliveryMetricsRecorder.Exhausted, 1, MetricLimit, cts.Token))
            .Should().BeTrue();
        bus.Metrics.Count(DelayedRedeliveryMetricsRecorder.Scheduled).Should().Be(3);
        bus.Metrics.Count(DelayedRedeliveryMetricsRecorder.Exhausted).Should().Be(1);
    }

    [Fact]
    public async Task LongestLevel_AtMaximumMessageTtl_IsAcceptedByBrokerAndHoldsTheCopy()
    {
        using var cts = NewTestCts();
        await using var harness = new RabbitMqDelayedRedeliveryHarness(fixture);

        DrTopology topology = harness.NewTopology("longest", LongestInterval);
        var scenario = new DrScenario { ShouldFail = static _ => true };

        // The broker declares the level queue with x-message-ttl 4 294 967 000 ms; a refusal would fail the start.
        await using DrBus bus = await harness.StartBusAsync(topology, scenario, ct: cts.Token);

        await harness.PublishRawAsync(topology.SourceQueue, new DrPing("longest-1", "k"), headers: null, cts.Token);

        string level = topology.LevelQueues[0];
        (await harness.WaitForCountAsync(level, 1, WaitLimit, cts.Token)).Should().BeTrue(
            because: "the failed delivery must be parked in the longest level queue");
        (await bus.WaitForMetricAsync(
                DelayedRedeliveryMetricsRecorder.Scheduled, 1, MetricLimit, cts.Token, level: 1))
            .Should().BeTrue();

        (await harness.MessageCountAsync(level, cts.Token)).Should().Be(1u);
        (await harness.MessageCountAsync(topology.SourceQueue, cts.Token)).Should().Be(0u);
        (await harness.MessageCountAsync(topology.DeadLetterQueue, cts.Token)).Should().Be(0u);
        scenario.Deliveries.Should().ContainSingle();
        bus.Metrics.Count(DelayedRedeliveryMetricsRecorder.Scheduled, level: 1).Should().Be(1);
        bus.Metrics.Count(DelayedRedeliveryMetricsRecorder.Failed).Should().Be(0);
    }

    [Fact]
    public async Task LongestLevel_AboveMaximumMessageTtl_IsRejectedWhenTheHostIsBuilt()
    {
        using var cts = NewTestCts();
        await using var harness = new RabbitMqDelayedRedeliveryHarness(fixture);

        DrTopology topology = harness.NewTopology("above-ttl", AboveLimitInterval);

        Func<Task> start = () => harness.StartBusAsync(topology, new DrScenario(), ct: cts.Token);

        (await start.Should().ThrowAsync<BareWireConfigurationException>())
            .Which.OptionName.Should().Be("DeclareDelayedRedelivery.Intervals");

        Func<Task> levelCount = () => harness.MessageCountAsync(topology.LevelQueues[0], cts.Token);
        await levelCount.Should().ThrowAsync<KeyNotFoundException>(
            because: "the configuration is rejected before any queue is declared");
    }

    [Fact]
    public async Task DependencyOutage_ShorterThanSchedule_IsProcessedOnceWithoutLossOrOperator()
    {
        using var cts = NewTestCts();
        await using var harness = new RabbitMqDelayedRedeliveryHarness(fixture);
        var total = Stopwatch.StartNew();

        DrTopology topology = harness.NewTopology(
            "outage",
            TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(4));

        // The dependency is down for 7 s from the first delivery; the schedule (1+2+3+4 = 10 s) outlasts it.
        TimeSpan outage = TimeSpan.FromSeconds(7);
        TimeSpan? firstDeliveryAt = null;
        var scenario = new DrScenario
        {
            ShouldFail = delivery =>
            {
                firstDeliveryAt ??= delivery.At;
                return delivery.At - firstDeliveryAt.Value < outage;
            },
        };
        await using DrBus bus = await harness.StartBusAsync(topology, scenario, ct: cts.Token);

        await harness.PublishRawAsync(topology.SourceQueue, new DrPing("outage-1", "k"), headers: null, cts.Token);

        bool processed = await scenario.WaitForAsync(s => s.Successes.Count >= 1, WaitLimit, cts.Token);
        processed.Should().BeTrue(because: "the message must outlive the dependency outage without an operator");

        IReadOnlyList<DrDelivery> deliveries = scenario.Deliveries;
        DrDelivery success = scenario.Successes.Should().ContainSingle().Which;
        deliveries.Count(d => !d.Succeeded).Should().BeGreaterThanOrEqualTo(3);
        success.RedeliveryCount.Should().BeGreaterThanOrEqualTo(2);
        (await harness.MessageCountAsync(topology.DeadLetterQueue, cts.Token)).Should().Be(0u);
        bus.Metrics.Count(DelayedRedeliveryMetricsRecorder.Exhausted).Should().Be(0);
        total.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(60));
    }

    private static CancellationTokenSource NewTestCts()
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        cts.CancelAfter(TestTimeout);
        return cts;
    }

    private static List<(string? Reason, string? Queue)> DeathEntries(IReadOnlyBasicProperties properties)
    {
        var entries = new List<(string?, string?)>();
        if (properties.Headers is null
            || !properties.Headers.TryGetValue("x-death", out object? raw)
            || raw is not IEnumerable<object> list)
        {
            return entries;
        }

        foreach (object entry in list)
        {
            if (entry is IDictionary<string, object?> table)
            {
                entries.Add((Text(table, "reason"), Text(table, "queue")));
            }
        }

        return entries;
    }

    private static string? Text(IDictionary<string, object?> table, string key) =>
        table.TryGetValue(key, out object? value)
            ? value switch
            {
                byte[] bytes => Encoding.UTF8.GetString(bytes),
                string text => text,
                _ => null,
            }
            : null;
}
