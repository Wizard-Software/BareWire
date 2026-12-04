using AwesomeAssertions;
using BareWire.Abstractions.Exceptions;
using BareWire.IntegrationTests.Outbox;
using RabbitMQ.Client.Exceptions;

namespace BareWire.IntegrationTests.Transport;

/// <summary>
/// Tests of the level queues of RabbitMQ delayed redelivery as the broker holds them: the declared attributes
/// (checked by an equivalent re-declaration with literal expected arguments), the start check of a source queue
/// that would drop its oldest message, and the start check of a level queue the bus does not deploy and the broker
/// lacks. Publication is always raw (see <see cref="RabbitMqDelayedRedeliveryHarness"/>).
/// </summary>
/// <param name="fixture">The shared Aspire fixture (one broker for the whole delayed redelivery collection).</param>
[Collection(RabbitMqDelayedRedeliveryIsolation.Name)]
[Trait("Category", "Integration")]
public sealed class RabbitMqDelayedRedeliveryLevelQueueTests(AspireFixture fixture)
{
    private const long MaxLength = 1000;
    private const long MaxLengthBytes = 1_048_576;
    private const int PreconditionFailed = 406;

    private static readonly TimeSpan TestTimeout = TimeSpan.FromSeconds(90);

    [Fact]
    public async Task LevelQueues_AreDeclaredWithQuorumAtLeastOnceRejectPublishAndLengthLimits()
    {
        using var cts = NewTestCts();
        await using var harness = new RabbitMqDelayedRedeliveryHarness(fixture);

        DrTopology topology = harness.NewTopology(
            "level-attrs",
            [TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2)],
            static t => t with { LevelMaxLength = MaxLength, LevelMaxLengthBytes = MaxLengthBytes });
        await using DrBus bus = await harness.StartBusAsync(topology, new DrScenario(), ct: cts.Token);

        // The expected arguments are literals, not the production builder, so a defect in the builder cannot hide.
        for (int i = 0; i < topology.Intervals.Count; i++)
        {
            Dictionary<string, object?> expected = ExpectedLevelArguments(
                topology.SourceQueue, (long)topology.Intervals[i].TotalMilliseconds, "reject-publish");

            Func<Task> redeclare = () => harness.DeclareEquivalentAsync(topology.LevelQueues[i], expected, cts.Token);
            await redeclare.Should().NotThrowAsync(because: "the broker accepts only an equivalent re-declaration");
        }
    }

    [Fact]
    public async Task LevelQueues_RedeclaredWithDifferentOverflow_AreRejectedByBroker()
    {
        using var cts = NewTestCts();
        await using var harness = new RabbitMqDelayedRedeliveryHarness(fixture);

        DrTopology topology = harness.NewTopology(
            "level-neg",
            [TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2)],
            static t => t with { LevelMaxLength = MaxLength, LevelMaxLengthBytes = MaxLengthBytes });
        await using DrBus bus = await harness.StartBusAsync(topology, new DrScenario(), ct: cts.Token);

        Dictionary<string, object?> different = ExpectedLevelArguments(
            topology.SourceQueue, (long)topology.Intervals[0].TotalMilliseconds, "drop-head");

        Func<Task> redeclare = () => harness.DeclareEquivalentAsync(topology.LevelQueues[0], different, cts.Token);

        OperationInterruptedException failure =
            (await redeclare.Should().ThrowAsync<OperationInterruptedException>()).Which;
        failure.ShutdownReason.Should().NotBeNull();
        failure.ShutdownReason!.ReplyCode.Should().Be(PreconditionFailed);
    }

    [Fact]
    public async Task SourceQueueWithDropHead_FailsBusStart()
    {
        using var cts = NewTestCts();
        await using var harness = new RabbitMqDelayedRedeliveryHarness(fixture);

        DrTopology topology = harness.NewTopology(
            "source-drop-head", [TimeSpan.FromSeconds(1)], static t => t with { SourceDropHead = true });

        Func<Task> start = () => harness.StartBusAsync(topology, new DrScenario(), ct: cts.Token);

        BareWireConfigurationException failure = (await start.Should().ThrowAsync<BareWireConfigurationException>()).Which;
        failure.OptionName.Should().Be($"{topology.SourceQueue}.x-overflow");
    }

    [Fact]
    public async Task LevelQueueMissingOnBroker_FailsBusStartOnPassiveDeclare()
    {
        using var cts = NewTestCts();
        await using var harness = new RabbitMqDelayedRedeliveryHarness(fixture);

        DrTopology topology = harness.NewTopology(
            "level-missing",
            [TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2)],
            static t => t with { LevelMaxLength = MaxLength, LevelMaxLengthBytes = MaxLengthBytes });
        var options = new DrBusOptions { BusTopologyWithoutLevelQueues = true };

        // The bus deploys only the source and dead-letter queues, and nobody created the level queues.
        Func<Task> start = () => harness.StartBusAsync(topology, new DrScenario(), options, cts.Token);

        BareWireConfigurationException failure = (await start.Should().ThrowAsync<BareWireConfigurationException>()).Which;
        failure.OptionName.Should().Be("DeclareDelayedRedelivery.LevelQueues");

        // Positive control: once the level queues exist, the very same topology starts.
        for (int i = 0; i < topology.Intervals.Count; i++)
        {
            await harness.DeclareEquivalentAsync(
                topology.LevelQueues[i],
                ExpectedLevelArguments(
                    topology.SourceQueue, (long)topology.Intervals[i].TotalMilliseconds, "reject-publish"),
                cts.Token);
        }

        await using DrBus bus = await harness.StartBusAsync(topology, new DrScenario(), options, cts.Token);
        bus.Host.Should().NotBeNull();
    }

    private static Dictionary<string, object?> ExpectedLevelArguments(string sourceQueue, long ttlMs, string overflow) =>
        new()
        {
            ["x-queue-type"] = "quorum",
            ["x-message-ttl"] = ttlMs,
            ["x-dead-letter-exchange"] = string.Empty,
            ["x-dead-letter-routing-key"] = sourceQueue,
            ["x-dead-letter-strategy"] = "at-least-once",
            ["x-overflow"] = overflow,
            ["x-max-length"] = MaxLength,
            ["x-max-length-bytes"] = MaxLengthBytes,
        };

    private static CancellationTokenSource NewTestCts()
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        cts.CancelAfter(TestTimeout);
        return cts;
    }
}
