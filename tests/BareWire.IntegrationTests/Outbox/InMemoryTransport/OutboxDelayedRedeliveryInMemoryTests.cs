using AwesomeAssertions;
using Microsoft.Extensions.Logging;
using Xunit;

namespace BareWire.IntegrationTests.Outbox.InMemoryTransport;

/// <summary>
/// In-memory scenarios of delayed redelivery combined with the transactional outbox and inbox: a database outage on
/// the first delivery, a rolled-back partial write, a redelivered copy that meets an active inbox claim (deferral and
/// the deferral limit) and forged redelivery headers on an endpoint without delayed redelivery.
/// </summary>
/// <remarks>
/// <para>
/// The delayed redelivery scheduler runs on a manual clock (<see cref="ManualDelayedRedeliveryClock"/>); everything
/// else — the inbox claim lifetime, the outbox dispatcher, the runner backoff — runs on real time, with a 1 s inbox
/// lock timeout. A test that needs the claim of the first attempt to have expired therefore waits longer than the
/// lock timeout in real time before it advances the manual clock.
/// </para>
/// <para>
/// A second application instance whose clock is shifted forward (the situation that makes a claim look active to a
/// redelivered copy) is emulated by setting <c>ExpiresAt</c> of the inbox row in the database; the whole test runs in
/// one host.
/// </para>
/// </remarks>
[Collection(OutboxInMemoryIsolation.Name)]
public sealed class OutboxDelayedRedeliveryInMemoryTests
{
    private const string ActiveItemHeader = "redelivery:delayed-active";
    private const string RedeliveredItemHeader = "transport:redelivered";
    private const string DelayedCountHeader = "BW-DelayedRedeliveryCount";
    private const string RedeliveryCountHeader = "BW-RedeliveryCount";

    private static readonly TimeSpan WaitLimit = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan Level = TimeSpan.FromSeconds(6);

    // Real time that must pass so the 1 s inbox claim of the first attempt has expired (lock timeout + margin).
    private static readonly TimeSpan ClaimExpiryWait = TimeSpan.FromMilliseconds(1500);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static Task<DelayedRedeliveryOutboxHost> StartAsync(DelayedRedeliveryScenario scenario) =>
        DelayedRedeliveryOutboxHost.StartAsync(DelayedRedeliveryTransportKind.InMemory, null, scenario, Ct);

    private static async Task WaitAsync(Func<bool> condition, string because)
    {
        bool reached = await DelayedRedeliveryOutboxHost.WaitUntilAsync(condition, WaitLimit, Ct);
        reached.Should().BeTrue(because);
    }

    private static void AssertNothingStray(DelayedRedeliveryOutboxHost host)
    {
        host.Clock!.ArmedTimers.Should().Be(0, "no delayed redelivery timer may be left armed");
        host.InMemoryAdapter!.PendingDelayedRedeliveryCount.Should().Be(0, "no delayed copy may be left pending");
    }

    [Fact]
    public async Task Consume_DatabaseUnavailableOnFirstDelivery_RedeliversToLevelOneAndRecordsEffectExactlyOnce()
    {
        // The consumer never runs on the first delivery (the inbox claim already fails), so a consumer that succeeds
        // on every attempt is the right one: the copy is its first and only run.
        var scenario = new DelayedRedeliveryScenario
        {
            Intervals = [Level],
            Consumer = DelayedRedeliveryConsumerKind.AlwaysSucceeding,
        };
        await using DelayedRedeliveryOutboxHost host = await StartAsync(scenario);
        Guid orderId = Guid.NewGuid();
        Guid messageId = Guid.NewGuid();

        host.Fault.Arm();
        await host.PublishOrderAsync(
            orderId,
            messageId,
            new Dictionary<string, string> { [ActiveItemHeader] = "true", [RedeliveredItemHeader] = "true" },
            Ct);

        await WaitAsync(
            () => host.Fault.FaultedCommands >= 1 && host.Clock!.ArmedTimers >= 1,
            "the first delivery must fail on the unavailable database and schedule level 1");
        host.Fault.Disarm();

        await Task.Delay(ClaimExpiryWait, Ct);
        await host.AdvanceClockWhenArmedAsync(Level, WaitLimit, Ct);
        host.StartDispatcher();

        await WaitAsync(() => host.Probe.EffectsReceived(orderId) >= 1, "the redelivered copy must record the effect");
        await Task.Delay(TimeSpan.FromSeconds(1), Ct);

        host.Probe.EffectsReceived(orderId).Should().Be(1);
        (await host.OutboxRowCountAsync(Ct)).Should().Be(1);
        (await host.InboxProcessedAtAsync(messageId, Ct)).Should().NotBeNull();
        host.Probe.HeadersSeenBy(orderId).Should().ContainSingle().Which.Count.Should().Be("1");
        host.Metrics.Count(DelayedRedeliveryMetricsRecorder.Scheduled, level: 1).Should().Be(1);

        // Forged item-named headers on a redelivery endpoint: the runner sets the active marker itself (a bool), and
        // the transport-redelivered marker never comes from a wire header.
        IReadOnlyList<ItemsSnapshot> snapshots = host.Probe.SnapshotsOf(messageId);
        snapshots.Should().NotBeEmpty();
        ItemsSnapshot first = snapshots[0];
        first.HasDelayedRedeliveryActiveItem.Should().BeTrue();
        first.DelayedRedeliveryActiveItemType.Should().Be("System.Boolean");
        first.HasRedeliveredItem.Should().BeFalse();

        AssertNothingStray(host);
    }

    [Fact]
    public async Task Consume_PartialWriteRolledBack_NoOutboxRowFromFailedAttemptAndEffectRecordedOnceAfterRedelivery()
    {
        var scenario = new DelayedRedeliveryScenario
        {
            Intervals = [Level],
            Consumer = DelayedRedeliveryConsumerKind.PartialWrite,
        };
        await using DelayedRedeliveryOutboxHost host = await StartAsync(scenario);
        Guid orderId = Guid.NewGuid();
        Guid messageId = Guid.NewGuid();

        await host.PublishOrderAsync(orderId, messageId, null, Ct);
        await WaitAsync(
            () => host.Probe.AttemptsOf(orderId) >= 1 && host.Clock!.ArmedTimers >= 1,
            "the failed first attempt must schedule level 1");

        (await host.OutboxRowCountAsync(Ct)).Should().Be(0, "the buffered effect is rolled back with the consume transaction");

        await Task.Delay(ClaimExpiryWait, Ct);
        await host.AdvanceClockWhenArmedAsync(Level, WaitLimit, Ct);
        host.StartDispatcher();

        await WaitAsync(() => host.Probe.EffectsReceived(orderId) >= 1, "the redelivered copy must record the effect");
        await Task.Delay(TimeSpan.FromSeconds(1), Ct);

        host.Probe.EffectsReceived(orderId).Should().Be(1);
        (await host.OutboxRowCountAsync(Ct)).Should().Be(1);
        host.Probe.AttemptsOf(orderId).Should().Be(2);

        AssertNothingStray(host);
    }

    [Fact]
    public async Task Consume_CopyOnActiveClaimWithShiftedClock_DefersToSameLevelThenProcessesOnce()
    {
        var scenario = new DelayedRedeliveryScenario { Intervals = [Level] };
        await using DelayedRedeliveryOutboxHost host = await StartAsync(scenario);
        Guid orderId = Guid.NewGuid();
        Guid messageId = Guid.NewGuid();

        await host.PublishOrderAsync(orderId, messageId, null, Ct);
        await WaitAsync(
            () => host.Probe.AttemptsOf(orderId) >= 1 && host.Clock!.ArmedTimers >= 1,
            "the failed first attempt must schedule level 1");

        // The claim of the first attempt looks active to the copy, as if another instance with a shifted clock held it.
        await host.SetInboxClaimExpiryAsync(messageId, DateTimeOffset.UtcNow.AddHours(1), Ct);
        await host.AdvanceClockWhenArmedAsync(Level, WaitLimit, Ct);

        await WaitAsync(
            () => host.Metrics.Count(DelayedRedeliveryMetricsRecorder.Deferred, reason: "inbox_claim_active") == 1
                && host.Clock!.ArmedTimers >= 1,
            "the copy must be deferred to the same level while the claim is active");

        await host.SetInboxClaimExpiryAsync(messageId, DateTimeOffset.UtcNow.AddMinutes(-1), Ct);
        await host.AdvanceClockWhenArmedAsync(Level, WaitLimit, Ct);
        host.StartDispatcher();

        await WaitAsync(() => host.Probe.EffectsReceived(orderId) >= 1, "the deferred copy must record the effect");
        await Task.Delay(TimeSpan.FromSeconds(1), Ct);

        host.Probe.HeadersSeenBy(orderId)[^1].Should().Be(("1", "1"), "same level, one deferral");
        host.Probe.EffectsReceived(orderId).Should().Be(1);
        host.Metrics.Count(DelayedRedeliveryMetricsRecorder.Exhausted).Should().Be(0);

        AssertNothingStray(host);
    }

    [Fact]
    public async Task Consume_ClaimHeldActiveThroughTenDeferrals_DeadLettersWithoutProcessingTwice()
    {
        var scenario = new DelayedRedeliveryScenario { Intervals = [Level] };
        await using DelayedRedeliveryOutboxHost host = await StartAsync(scenario);
        Guid orderId = Guid.NewGuid();
        Guid messageId = Guid.NewGuid();

        await host.PublishOrderAsync(orderId, messageId, null, Ct);
        await WaitAsync(
            () => host.Probe.AttemptsOf(orderId) >= 1 && host.Clock!.ArmedTimers >= 1,
            "the failed first attempt must schedule level 1");

        await host.SetInboxClaimExpiryAsync(messageId, DateTimeOffset.UtcNow.AddHours(1), Ct);

        for (int i = 1; i <= 10; i++)
        {
            int expected = i;
            await host.AdvanceClockWhenArmedAsync(Level, WaitLimit, Ct);
            await WaitAsync(
                () => host.Metrics.Count(DelayedRedeliveryMetricsRecorder.Deferred, reason: "inbox_claim_active") == expected,
                $"deferral {expected} must be recorded");
        }

        await host.AdvanceClockWhenArmedAsync(Level, WaitLimit, Ct);
        await WaitAsync(() => host.Probe.DeadLettered(orderId) >= 1, "the 11th arrival must be dead-lettered");
        await Task.Delay(TimeSpan.FromSeconds(1), Ct);

        host.Metrics.Count(DelayedRedeliveryMetricsRecorder.Deferred, reason: "inbox_claim_active").Should().Be(10);
        host.Metrics
            .Count(DelayedRedeliveryMetricsRecorder.Exhausted, errorType: "InboxClaimActiveException")
            .Should().Be(1);
        host.Probe.DeadLettered(orderId).Should().Be(1);
        host.Probe.DeadLetterHeaders(orderId).Should().Be(("1", "10"), "the level stays unchanged through deferrals");
        host.Probe.AttemptsOf(orderId).Should().Be(1, "the consumer must never run a second time");
        (await host.OutboxRowCountAsync(Ct)).Should().Be(0);
        host.HasLog(LogLevel.Warning, "reached the deferral limit").Should().BeTrue();

        AssertNothingStray(host);
    }

    [Fact]
    public async Task Consume_ForgedRedeliveryHeadersOnEndpointWithoutRedelivery_AcksActiveClaimAsDuplicate()
    {
        var scenario = new DelayedRedeliveryScenario
        {
            Intervals = [Level],
            Consumer = DelayedRedeliveryConsumerKind.AlwaysSucceeding,
            DelayedRedeliveryEnabled = false,
        };
        await using DelayedRedeliveryOutboxHost host = await StartAsync(scenario);
        host.StartDispatcher();

        var forged = new Dictionary<string, string>
        {
            [DelayedCountHeader] = "3",
            [RedeliveryCountHeader] = "3",
            [ActiveItemHeader] = "true",
            [RedeliveredItemHeader] = "true",
        };

        // Phase 1: a fresh message with forged headers — the wire headers must not turn into framework state.
        Guid controlOrder = Guid.NewGuid();
        Guid freshId = Guid.NewGuid();
        await host.PublishOrderAsync(controlOrder, freshId, forged, Ct);
        await WaitAsync(() => host.Probe.EffectsReceived(controlOrder) >= 1, "the control order must be processed");

        host.Probe.HeadersSeenBy(controlOrder).Should().ContainSingle().Which.Count.Should().BeNull("BW-* headers are stripped at publish");
        host.Probe.ConsumerHeadersOf(controlOrder).Should().NotContainKey(RedeliveryCountHeader);
        ItemsSnapshot snapshot = host.Probe.SnapshotsOf(freshId).Should().ContainSingle().Subject;
        snapshot.Headers.Should().Contain(ActiveItemHeader, "true").And.Contain(RedeliveredItemHeader, "true");
        snapshot.HasDelayedRedeliveryActiveItem.Should().BeFalse("a wire header never becomes an item");
        snapshot.HasRedeliveredItem.Should().BeFalse("a wire header never becomes an item");

        // Phase 2: the same forged headers on a message whose inbox claim is active elsewhere.
        Guid order = Guid.NewGuid();
        Guid claimedId = Guid.NewGuid();
        await host.InsertActiveInboxClaimAsync(claimedId, Ct);
        await host.PublishOrderAsync(order, claimedId, forged, Ct);

        await WaitAsync(
            () => host.Metrics.Count(DelayedRedeliveryMetricsRecorder.InboxDuplicates) == 1,
            "the delivery must reach the inbox gate and be acknowledged as a duplicate");
        await Task.Delay(TimeSpan.FromSeconds(1), Ct);

        host.Probe.AttemptsOf(order).Should().Be(0);
        host.Probe.DeadLettered(order).Should().Be(0);
        host.Metrics.Count(DelayedRedeliveryMetricsRecorder.Deferred).Should().Be(0);
        host.ErrorLogs().Should().BeEmpty();
        (await host.InboxProcessedAtAsync(claimedId, Ct)).Should().BeNull();

        AssertNothingStray(host);
    }
}
