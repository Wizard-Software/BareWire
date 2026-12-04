using System.Diagnostics;
using AwesomeAssertions;
using BareWire.Abstractions.Exceptions;
using BareWire.IntegrationTests.Outbox;
using RabbitMQ.Client;
using RabbitMQ.Client.Exceptions;

namespace BareWire.IntegrationTests.Transport;

/// <summary>
/// Failure-path tests of RabbitMQ delayed redelivery on a real broker: an ambiguous confirm (at-least-once duplicate),
/// a full level queue, a missing declaration, a level queue deleted at runtime, totality of the redelivery stage
/// when no channel can be acquired (sequential pump and <c>OrderedBy</c> lanes) and a consumer restart while a copy
/// waits in a level queue. Publication is always raw (see <see cref="RabbitMqDelayedRedeliveryHarness"/>).
/// </summary>
[Collection(RabbitMqDelayedRedeliveryIsolation.Name)]
[Trait("Category", "Integration")]
public sealed class RabbitMqDelayedRedeliveryFailureTests(AspireFixture fixture)
{
    private static readonly TimeSpan TestTimeout = TimeSpan.FromSeconds(90);
    private static readonly TimeSpan WaitLimit = TimeSpan.FromSeconds(45);
    private static readonly TimeSpan MetricLimit = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task ConfirmTimeout_WhenCopyWasAccepted_DeliversDuplicateAtLeastOnce()
    {
        using var cts = NewTestCts();
        await using var harness = new RabbitMqDelayedRedeliveryHarness(fixture);

        DrTopology topology = harness.NewTopology("confirm-timeout", TimeSpan.FromSeconds(2));
        var scenario = new DrScenario { ShouldFail = static d => d.Attempt == 1 };
        var options = new DrBusOptions
        {
            ConfirmTimeout = TimeSpan.FromSeconds(1),
            ConfigureAdapter = static adapter =>
            {
                Func<CancellationToken, Task<IChannel>> original = adapter.CreateDelayedRedeliveryChannel;
                adapter.CreateDelayedRedeliveryChannel = async ct =>
                    ConfirmWithholdingChannel.Wrap(await original(ct), withheldPublishes: 1);
            },
        };
        await using DrBus bus = await harness.StartBusAsync(topology, scenario, options, cts.Token);

        await harness.PublishRawAsync(topology.SourceQueue, new DrPing("dup-1", "k"), headers: null, cts.Token);

        bool twice = await scenario.WaitForAsync(s => s.Successes.Count >= 2, WaitLimit, cts.Token);
        twice.Should().BeTrue(because: "the original returns by requeue and the accepted copy returns from the level");

        IReadOnlyList<DrDelivery> successes = scenario.Successes;
        successes.Should().HaveCount(2);
        successes.Select(d => d.Id).Should().OnlyContain(id => id == "dup-1");
        successes.Select(d => d.RedeliveryCount).Order().Should().Equal(0, 1);

        (await bus.WaitForMetricAsync(
                DelayedRedeliveryMetricsRecorder.Failed, 1, MetricLimit, cts.Token, reason: "timeout"))
            .Should().BeTrue();
        bus.Metrics.Count(DelayedRedeliveryMetricsRecorder.Failed, reason: "timeout").Should().Be(1);
        (await harness.MessageCountAsync(topology.DeadLetterQueue, cts.Token)).Should().Be(0u);
    }

    [Fact]
    public async Task FullLevelQueue_WhenLevelIsOverQuorumLimit_NacksThirdCopyAndDeadLettersItsOriginal()
    {
        using var cts = NewTestCts();
        await using var harness = new RabbitMqDelayedRedeliveryHarness(fixture);

        // A 120 s interval keeps every copy in the level queue for the whole test.
        DrTopology topology = harness.NewTopology(
            "full-level", [TimeSpan.FromSeconds(120)], static t => t with { LevelMaxLength = 1 });
        string level = topology.LevelQueues[0];
        var scenario = new DrScenario { ShouldFail = static _ => true };
        await using DrBus bus = await harness.StartBusAsync(topology, scenario, ct: cts.Token);

        // A quorum queue with reject-publish checks the limit after the enqueue, so it accepts MaxLength + 1 copies.
        await harness.PublishRawAsync(topology.SourceQueue, new DrPing("A", "k"), headers: null, cts.Token);
        (await harness.WaitForCountAsync(level, 1, WaitLimit, cts.Token)).Should().BeTrue();
        await harness.PublishRawAsync(topology.SourceQueue, new DrPing("B", "k"), headers: null, cts.Token);
        (await harness.WaitForCountAsync(level, 2, WaitLimit, cts.Token)).Should().BeTrue();
        await harness.PublishRawAsync(topology.SourceQueue, new DrPing("C", "k"), headers: null, cts.Token);
        (await harness.WaitForCountAsync(topology.DeadLetterQueue, 1, WaitLimit, cts.Token)).Should().BeTrue(
            because: "the third copy is nacked by the full level queue and its original is dead-lettered");

        (await bus.WaitForMetricAsync(
                DelayedRedeliveryMetricsRecorder.Failed, 1, MetricLimit, cts.Token, reason: "confirm_nack"))
            .Should().BeTrue();
        (await bus.WaitForMetricAsync(
                DelayedRedeliveryMetricsRecorder.Scheduled, 2, MetricLimit, cts.Token, level: 1))
            .Should().BeTrue();

        (await harness.MessageCountAsync(level, cts.Token)).Should().Be(2u);
        (await harness.MessageCountAsync(topology.SourceQueue, cts.Token)).Should().Be(0u);

        BasicGetResult dead = await harness.GetAsync(topology.DeadLetterQueue, cts.Token)
            ?? throw new InvalidOperationException("The dead-letter queue reported a message but gave none.");
        dead.BasicProperties.MessageId.Should().Be("C");

        var parked = new List<string?>();
        for (int i = 0; i < 2; i++)
        {
            BasicGetResult copy = await harness.GetAsync(level, cts.Token)
                ?? throw new InvalidOperationException("The level queue reported a message but gave none.");
            parked.Add(copy.BasicProperties.MessageId);
        }

        parked.Should().BeEquivalentTo(["A", "B"]);
        bus.Metrics.Count(DelayedRedeliveryMetricsRecorder.Failed, reason: "confirm_nack").Should().Be(1);
        bus.Metrics.Count(DelayedRedeliveryMetricsRecorder.Scheduled, level: 1).Should().Be(2);
    }

    [Fact]
    public async Task MissingDeclaration_EndpointWithRedelivery_FailsBusStart()
    {
        using var cts = NewTestCts();
        await using var harness = new RabbitMqDelayedRedeliveryHarness(fixture);

        DrTopology topology = harness.NewTopology("missing-decl", TimeSpan.FromSeconds(1));
        var options = new DrBusOptions { DeclareDelayedRedelivery = false };

        Func<Task> start = () => harness.StartBusAsync(topology, new DrScenario(), options, cts.Token);

        BareWireConfigurationException failure = (await start.Should().ThrowAsync<BareWireConfigurationException>()).Which;
        failure.OptionName.Should().Contain(topology.SourceQueue).And.Contain(".DelayedRedelivery");
    }

    [Fact]
    public async Task LevelQueueDeletedAtRuntime_CopyIsReturnedAndOriginalDeadLettered()
    {
        using var cts = NewTestCts();
        await using var harness = new RabbitMqDelayedRedeliveryHarness(fixture);

        DrTopology topology = harness.NewTopology("level-deleted", TimeSpan.FromSeconds(2));
        var scenario = new DrScenario { ShouldFail = static _ => true };
        await using DrBus bus = await harness.StartBusAsync(topology, scenario, ct: cts.Token);

        await harness.DeleteQueueAsync(topology.LevelQueues[0], cts.Token);
        await harness.PublishRawAsync(topology.SourceQueue, new DrPing("gone-1", "k"), headers: null, cts.Token);

        (await harness.WaitForCountAsync(topology.DeadLetterQueue, 1, WaitLimit, cts.Token)).Should().BeTrue(
            because: "an unroutable copy is returned and the original must not be lost");

        BasicGetResult dead = await harness.GetAsync(topology.DeadLetterQueue, cts.Token)
            ?? throw new InvalidOperationException("The dead-letter queue reported a message but gave none.");
        dead.BasicProperties.MessageId.Should().Be("gone-1");

        (await bus.WaitForMetricAsync(
                DelayedRedeliveryMetricsRecorder.Failed, 1, MetricLimit, cts.Token, reason: "returned"))
            .Should().BeTrue();
        bus.Metrics.Count(DelayedRedeliveryMetricsRecorder.Failed, reason: "returned").Should().Be(1);
        (await harness.MessageCountAsync(topology.SourceQueue, cts.Token)).Should().Be(0u);
    }

    [Fact]
    public async Task ChannelAcquireFailure_PumpResumesAfterBackoff_ProcessesOtherMessageBetweenAttempts()
    {
        using var cts = NewTestCts();
        await using var harness = new RabbitMqDelayedRedeliveryHarness(fixture);

        DrTopology topology = harness.NewTopology("acquire-pump", TimeSpan.FromSeconds(1));
        var scenario = NewAcquireScenario();
        await using DrBus bus = await harness.StartBusAsync(topology, scenario, AcquireFailureOptions(), cts.Token);

        await PublishAThenBAsync(harness, topology, "k", "k", scenario, cts.Token);

        bool done = await scenario.WaitForAsync(
            s => s.Successes.Any(d => d is { Id: "A", RedeliveryCount: 1 }) && s.Successes.Any(d => d.Id == "B"),
            WaitLimit,
            cts.Token);
        done.Should().BeTrue();

        IReadOnlyList<DrDelivery> aFirstDeliveries = [.. scenario.Deliveries.Where(d => d is { Id: "A", RedeliveryCount: 0 })];
        aFirstDeliveries.Should().HaveCount(3);
        (aFirstDeliveries[1].At - aFirstDeliveries[0].At).TotalSeconds.Should().BeGreaterThanOrEqualTo(1.9);
        (aFirstDeliveries[2].At - aFirstDeliveries[1].At).TotalSeconds.Should().BeGreaterThanOrEqualTo(3.9);

        DrDelivery aOk = scenario.Successes.Single(d => d.Id == "A");
        DrDelivery bOk = scenario.Successes.Single(d => d.Id == "B");
        aOk.RedeliveryCount.Should().Be(1);
        aFirstDeliveries[0].Seq.Should().BeLessThan(bOk.Seq);
        bOk.Seq.Should().BeLessThan(aOk.Seq, because: "the pump resumes after the backoff, so B runs between A attempts");

        (await bus.WaitForMetricAsync(
                DelayedRedeliveryMetricsRecorder.Failed, 2, MetricLimit, cts.Token, reason: "publish_error"))
            .Should().BeTrue();
        bus.Metrics.Count(DelayedRedeliveryMetricsRecorder.Failed, reason: "publish_error").Should().Be(2);
        (await harness.MessageCountAsync(topology.DeadLetterQueue, cts.Token)).Should().Be(0u);
    }

    [Fact]
    public async Task ChannelAcquireFailure_OrderedBySameKey_LaneResumesAfterBackoff()
    {
        using var cts = NewTestCts();
        await using var harness = new RabbitMqDelayedRedeliveryHarness(fixture);

        const string KeyA = "k";
        const string KeyB = "k";
        RabbitMqDelayedRedeliveryHarness.LaneOf(KeyB).Should().Be(
            RabbitMqDelayedRedeliveryHarness.LaneOf(KeyA), because: "both messages must resolve to the same lane");

        DrTopology topology = harness.NewTopology("acquire-same", TimeSpan.FromSeconds(1));
        var scenario = NewAcquireScenario();
        var options = AcquireFailureOptions() with { OrderedByKey = true };
        await using DrBus bus = await harness.StartBusAsync(topology, scenario, options, cts.Token);

        await PublishAThenBAsync(harness, topology, KeyA, KeyB, scenario, cts.Token);

        bool done = await scenario.WaitForAsync(
            s => s.Successes.Any(d => d is { Id: "A", RedeliveryCount: 1 }) && s.Successes.Any(d => d.Id == "B"),
            WaitLimit,
            cts.Token);
        done.Should().BeTrue(because: "the lane of the key must resume after the backoff and not be abandoned");

        DrDelivery a1 = scenario.Deliveries.First(d => d.Id == "A");
        DrDelivery aOk = scenario.Successes.Single(d => d.Id == "A");
        DrDelivery bOk = scenario.Successes.Single(d => d.Id == "B");
        aOk.RedeliveryCount.Should().Be(1);
        a1.Seq.Should().BeLessThan(bOk.Seq);
        bOk.Seq.Should().BeLessThan(aOk.Seq);

        (await bus.WaitForMetricAsync(
                DelayedRedeliveryMetricsRecorder.Failed, 2, MetricLimit, cts.Token, reason: "publish_error"))
            .Should().BeTrue();
        bus.Metrics.Count(DelayedRedeliveryMetricsRecorder.Failed, reason: "publish_error").Should().Be(2);
        (await harness.MessageCountAsync(topology.DeadLetterQueue, cts.Token)).Should().Be(0u);
    }

    [Fact]
    public async Task ChannelAcquireFailure_OrderedByDifferentKeys_OtherLaneIsNotBlockedByBackoff()
    {
        using var cts = NewTestCts();
        await using var harness = new RabbitMqDelayedRedeliveryHarness(fixture);

        const string KeyA = "k1";
        string keyB = RabbitMqDelayedRedeliveryHarness.FindKeyOnDifferentLane(KeyA);
        RabbitMqDelayedRedeliveryHarness.LaneOf(KeyA).Should().NotBe(
            RabbitMqDelayedRedeliveryHarness.LaneOf(keyB), because: "the keys must map to different lanes");

        DrTopology topology = harness.NewTopology("acquire-diff", TimeSpan.FromSeconds(1));
        var scenario = NewAcquireScenario();
        var options = AcquireFailureOptions() with { OrderedByKey = true };
        await using DrBus bus = await harness.StartBusAsync(topology, scenario, options, cts.Token);

        await PublishAThenBAsync(harness, topology, KeyA, keyB, scenario, cts.Token);

        bool done = await scenario.WaitForAsync(
            s => s.Successes.Any(d => d is { Id: "A", RedeliveryCount: 1 }) && s.Successes.Any(d => d.Id == "B"),
            WaitLimit,
            cts.Token);
        done.Should().BeTrue();

        IReadOnlyList<DrDelivery> aDeliveries = [.. scenario.Deliveries.Where(d => d is { Id: "A", RedeliveryCount: 0 })];
        aDeliveries.Should().HaveCountGreaterThanOrEqualTo(2);
        DrDelivery bOk = scenario.Successes.Single(d => d.Id == "B");
        DrDelivery aOk = scenario.Successes.Single(d => d.Id == "A");
        aOk.RedeliveryCount.Should().Be(1);
        bOk.Seq.Should().BeLessThan(
            aDeliveries[1].Seq, because: "another lane must run while the lane of A is in backoff");

        (await bus.WaitForMetricAsync(
                DelayedRedeliveryMetricsRecorder.Failed, 2, MetricLimit, cts.Token, reason: "publish_error"))
            .Should().BeTrue();
        bus.Metrics.Count(DelayedRedeliveryMetricsRecorder.Failed, reason: "publish_error").Should().Be(2);
        (await harness.MessageCountAsync(topology.DeadLetterQueue, cts.Token)).Should().Be(0u);
    }

    [Fact]
    public async Task ConsumerRestart_WhileCopyWaitsInLevelQueue_DeliversAfterStartWithoutLoss()
    {
        using var cts = NewTestCts();
        await using var harness = new RabbitMqDelayedRedeliveryHarness(fixture);

        TimeSpan interval = TimeSpan.FromSeconds(10);
        DrTopology topology = harness.NewTopology("restart", interval);

        // The failure timestamp is taken inside the consumer decision, i.e. when host 1 actually fails the message.
        long failedAt = 0;
        var firstScenario = new DrScenario
        {
            ShouldFail = _ =>
            {
                Volatile.Write(ref failedAt, Stopwatch.GetTimestamp());
                return true;
            },
        };

        var secondScenario = new DrScenario();
        TimeSpan stopTook;
        DrBus first = await harness.StartBusAsync(topology, firstScenario, ct: cts.Token);
        try
        {
            await harness.PublishRawAsync(topology.SourceQueue, new DrPing("restart-1", "k"), headers: null, cts.Token);

            (await harness.WaitForCountAsync(topology.LevelQueues[0], 1, WaitLimit, cts.Token)).Should().BeTrue();
            (await first.WaitForMetricAsync(
                    DelayedRedeliveryMetricsRecorder.Scheduled, 1, MetricLimit, cts.Token, level: 1))
                .Should().BeTrue();
        }
        finally
        {
            await first.DisposeAsync();
            long failedTimestamp = Volatile.Read(ref failedAt);
            stopTook = failedTimestamp == 0 ? TimeSpan.MaxValue : Stopwatch.GetElapsedTime(failedTimestamp);
        }

        Volatile.Read(ref failedAt).Should().NotBe(0, because: "host 1 must have failed the message");

        stopTook.Should().BeLessThan(
            TimeSpan.FromSeconds(8), because: "host 1 must be gone before the copy returns from a 10 s level");

        (await harness.WaitForCountAsync(topology.SourceQueue, 1, TimeSpan.FromSeconds(25), cts.Token))
            .Should().BeTrue(because: "the copy returns to the source while no consumer runs");

        await using DrBus second = await harness.StartBusAsync(topology, secondScenario, ct: cts.Token);

        bool delivered = await secondScenario.WaitForAsync(s => s.Successes.Count >= 1, WaitLimit, cts.Token);
        delivered.Should().BeTrue();

        secondScenario.Successes.Should().ContainSingle().Which.RedeliveryCount.Should().Be(1);
        firstScenario.Deliveries.Should().NotContain(d => d.RedeliveryCount == 1);
        (await harness.MessageCountAsync(topology.SourceQueue, cts.Token)).Should().Be(0u);
        (await harness.MessageCountAsync(topology.LevelQueues[0], cts.Token)).Should().Be(0u);
        (await harness.MessageCountAsync(topology.DeadLetterQueue, cts.Token)).Should().Be(0u);
    }

    // A fails on its first delivery cycle (RedeliveryCount 0); B always succeeds.
    private static DrScenario NewAcquireScenario() =>
        new() { ShouldFail = static d => d is { Id: "A", RedeliveryCount: 0 } };

    // Level interval 1 s and confirm timeout 5 s are pinned by the callers' topology and here; the first two
    // channel acquisitions fail, which sends the stage through its 2 s and 4 s backoffs.
    private static DrBusOptions AcquireFailureOptions() => new()
    {
        ConfirmTimeout = TimeSpan.FromSeconds(5),
        ConfigureAdapter = static adapter =>
        {
            Func<CancellationToken, Task<IChannel>> original = adapter.CreateDelayedRedeliveryChannel;
            int calls = 0;
            adapter.CreateDelayedRedeliveryChannel = ct =>
                Interlocked.Increment(ref calls) <= 2
                    ? throw new BrokerUnreachableException(new InvalidOperationException("Simulated acquire failure"))
                    : original(ct);
        },
    };

    private static async Task PublishAThenBAsync(
        RabbitMqDelayedRedeliveryHarness harness,
        DrTopology topology,
        string keyA,
        string keyB,
        DrScenario scenario,
        CancellationToken ct)
    {
        await harness.PublishRawAsync(topology.SourceQueue, new DrPing("A", keyA), headers: null, ct);
        (await scenario.WaitForAsync(s => s.Deliveries.Any(d => d.Id == "A"), WaitLimit, ct)).Should().BeTrue();
        await harness.PublishRawAsync(topology.SourceQueue, new DrPing("B", keyB), headers: null, ct);
    }

    private static CancellationTokenSource NewTestCts()
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        cts.CancelAfter(TestTimeout);
        return cts;
    }
}
