using AwesomeAssertions;
using BareWire.Transport.RabbitMQ;
using Microsoft.Extensions.Logging;
using RabbitMQ.Client;
using RabbitMQ.Client.Exceptions;
using Xunit;

namespace BareWire.IntegrationTests.Outbox;

/// <summary>
/// RabbitMQ scenarios of delayed redelivery combined with the transactional outbox and inbox: a database outage on
/// the first delivery, a rolled-back partial write, a redelivered copy that meets an active inbox claim (deferral and
/// the deferral limit), a failed copy publication followed by the requeued original meeting the active claim, a fresh
/// duplicate on an active claim, and forged redelivery headers on an endpoint without delayed redelivery.
/// </summary>
/// <remarks>
/// <para>
/// Everything runs on real time against a real broker: the level queues expire the copies by their message TTL (6 s,
/// or 15 s for the requeue scenarios), so each scenario waits (bounded) for the next delivery instead of advancing a
/// manual clock. The inbox lock timeout is 1 s (10 s for the requeue scenarios), which is why the first attempt's
/// claim is already expired when the copy of the first level comes back.
/// </para>
/// <para>
/// A second application instance whose clock is shifted forward (the situation that makes a claim look active to a
/// redelivered copy) is emulated by setting <c>ExpiresAt</c> of the inbox row in the database; the whole test runs in
/// one host.
/// </para>
/// <para>
/// This class starts its own AppHost (and so its own broker container), independent of every other fixture class;
/// every scenario uses unique, Guid-suffixed queue and exchange names. The connection string is never logged and
/// never part of an assertion message.
/// </para>
/// </remarks>
[Trait("Category", "Integration")]
public sealed class OutboxDelayedRedeliveryRabbitMqTests(AspireFixture fixture) : IClassFixture<AspireFixture>
{
    private const string ActiveItemHeader = "redelivery:delayed-active";
    private const string RedeliveredItemHeader = "transport:redelivered";
    private const string DelayedCountHeader = "BW-DelayedRedeliveryCount";
    private const string RedeliveryCountHeader = "BW-RedeliveryCount";
    private const string RedeliveredHeader = "BW-Redelivered";

    private static readonly TimeSpan WaitLimit = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan DeadLetterWaitLimit = TimeSpan.FromSeconds(150);
    private static readonly TimeSpan Level = TimeSpan.FromSeconds(6);
    private static readonly TimeSpan RequeueLevel = TimeSpan.FromSeconds(15);

    // Interval 6 s + polling interval + margin: long enough for a stray extra copy to show up.
    private static readonly TimeSpan QuietAfterLevel = TimeSpan.FromSeconds(8);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private Task<DelayedRedeliveryOutboxHost> StartAsync(DelayedRedeliveryScenario scenario) =>
        DelayedRedeliveryOutboxHost.StartAsync(
            DelayedRedeliveryTransportKind.RabbitMq, fixture.GetRabbitMqConnectionString(), scenario, Ct);

    private static async Task WaitAsync(Func<bool> condition, string because, TimeSpan? limit = null)
    {
        bool reached = await DelayedRedeliveryOutboxHost.WaitUntilAsync(condition, limit ?? WaitLimit, Ct);
        reached.Should().BeTrue(because);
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
            () => host.Fault.FaultedCommands >= 1
                && host.Metrics.Count(DelayedRedeliveryMetricsRecorder.Scheduled, level: 1) == 1,
            "the first delivery must fail on the unavailable database and schedule level 1");
        host.Fault.Disarm();
        host.StartDispatcher();

        await WaitAsync(() => host.Probe.EffectsReceived(orderId) >= 1, "the redelivered copy must record the effect");
        await Task.Delay(QuietAfterLevel, Ct);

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

        // The scheduled metric is the barrier: the failed attempt has been handled (rolled back) by then.
        await WaitAsync(
            () => host.Probe.AttemptsOf(orderId) >= 1
                && host.Metrics.Count(DelayedRedeliveryMetricsRecorder.Scheduled, level: 1) == 1,
            "the failed first attempt must schedule level 1");

        (await host.OutboxRowCountAsync(Ct)).Should().Be(0, "the buffered effect is rolled back with the consume transaction");

        host.StartDispatcher();

        await WaitAsync(() => host.Probe.EffectsReceived(orderId) >= 1, "the redelivered copy must record the effect");
        await Task.Delay(QuietAfterLevel, Ct);

        host.Probe.EffectsReceived(orderId).Should().Be(1);
        (await host.OutboxRowCountAsync(Ct)).Should().Be(1);
        host.Probe.AttemptsOf(orderId).Should().Be(2);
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
            () => host.Probe.AttemptsOf(orderId) >= 1
                && host.Metrics.Count(DelayedRedeliveryMetricsRecorder.Scheduled, level: 1) == 1,
            "the failed first attempt must schedule level 1");

        // The claim of the first attempt looks active to the copy (due back ~6 s after the failure), as if another
        // instance with a shifted clock held it.
        await host.SetInboxClaimExpiryAsync(messageId, DateTimeOffset.UtcNow.AddHours(1), Ct);

        await WaitAsync(
            () => host.Metrics.Count(DelayedRedeliveryMetricsRecorder.Deferred, reason: "inbox_claim_active") == 1,
            "the copy must be deferred to the same level while the claim is active");

        // Restore at once so the deferred copy (due back ~6 s later) finds the claim expired.
        await host.SetInboxClaimExpiryAsync(messageId, DateTimeOffset.UtcNow.AddMinutes(-1), Ct);
        host.StartDispatcher();

        await WaitAsync(() => host.Probe.EffectsReceived(orderId) >= 1, "the deferred copy must record the effect");
        await Task.Delay(QuietAfterLevel, Ct);

        (string? Count, string? Deferrals) last = host.Probe.HeadersSeenBy(orderId)[^1];
        last.Should().Be(("1", "1"), "same level, one deferral");
        host.Metrics.Count(DelayedRedeliveryMetricsRecorder.Deferred).Should().Be(1);
        host.Probe.EffectsReceived(orderId).Should().Be(1);
        host.Metrics.Count(DelayedRedeliveryMetricsRecorder.Exhausted).Should().Be(0);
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
            () => host.Probe.AttemptsOf(orderId) >= 1
                && host.Metrics.Count(DelayedRedeliveryMetricsRecorder.Scheduled, level: 1) == 1,
            "the failed first attempt must schedule level 1");

        await host.SetInboxClaimExpiryAsync(messageId, DateTimeOffset.UtcNow.AddHours(1), Ct);

        // Ten deferrals of 6 s each, then the 11th arrival is dead-lettered (~70 s with the broker round-trips).
        await WaitAsync(
            () => host.Probe.DeadLettered(orderId) >= 1,
            "the 11th arrival must be dead-lettered",
            DeadLetterWaitLimit);
        await Task.Delay(QuietAfterLevel, Ct);

        host.Metrics.Count(DelayedRedeliveryMetricsRecorder.Deferred, reason: "inbox_claim_active").Should().Be(10);
        host.Metrics
            .Count(DelayedRedeliveryMetricsRecorder.Exhausted, errorType: "InboxClaimActiveException")
            .Should().Be(1);
        host.Probe.DeadLettered(orderId).Should().Be(1);
        host.Probe.DeadLetterHeaders(orderId).Should().Be(("1", "10"), "the level stays unchanged through deferrals");
        host.Probe.AttemptsOf(orderId).Should().Be(1, "the consumer must never run a second time");
        (await host.OutboxRowCountAsync(Ct)).Should().Be(0);
        host.HasLog(LogLevel.Warning, "reached the deferral limit").Should().BeTrue();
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

        // Published raw (no bus): the headers reach the consumer exactly as an outside publisher would send them.
        // BW-Redelivered is also sent in a different case, and BW-RedeliveryCount is the in-memory transport's name.
        var forged = new Dictionary<string, string>
        {
            [DelayedCountHeader] = "3",
            [RedeliveredHeader] = "true",
            ["bw-redelivered"] = "true",
            [RedeliveryCountHeader] = "3",
            [ActiveItemHeader] = "true",
            [RedeliveredItemHeader] = "true",
        };

        // Phase 1: a fresh message with forged headers — the wire headers must not turn into framework state.
        Guid controlOrder = Guid.NewGuid();
        Guid freshId = Guid.NewGuid();
        await host.PublishRawRabbitMqOrderAsync(controlOrder, freshId, forged, Ct);
        await WaitAsync(() => host.Probe.EffectsReceived(controlOrder) >= 1, "the control order must be processed");

        host.Probe.HeadersSeenBy(controlOrder).Should().ContainSingle()
            .Which.Count.Should().Be("3", "the wire counter header arrives as a plain header");
        host.Probe.ConsumerHeadersOf(controlOrder).Keys
            .Where(k => string.Equals(k, RedeliveredHeader, StringComparison.OrdinalIgnoreCase)
                || string.Equals(k, RedeliveryCountHeader, StringComparison.OrdinalIgnoreCase))
            .Should().BeEmpty("neither a forged BW-Redelivered nor a forged BW-RedeliveryCount may reach the consumer");
        ItemsSnapshot snapshot = host.Probe.SnapshotsOf(freshId).Should().ContainSingle().Subject;
        snapshot.Headers.Should().Contain(ActiveItemHeader, "true").And.Contain(RedeliveredItemHeader, "true");
        snapshot.HasDelayedRedeliveryActiveItem.Should().BeFalse("a wire header never becomes an item");
        snapshot.HasRedeliveredItem.Should().BeFalse("a wire header never becomes an item");

        // Phase 2: the same forged headers on a message whose inbox claim is active elsewhere.
        Guid order = Guid.NewGuid();
        Guid claimedId = Guid.NewGuid();
        await host.InsertActiveInboxClaimAsync(claimedId, Ct);
        await host.PublishRawRabbitMqOrderAsync(order, claimedId, forged, Ct);

        await WaitAsync(
            () => host.Metrics.Count(DelayedRedeliveryMetricsRecorder.InboxDuplicates) == 1,
            "the delivery must reach the inbox gate and be acknowledged as a duplicate");
        await Task.Delay(TimeSpan.FromSeconds(3), Ct);

        host.Probe.AttemptsOf(order).Should().Be(0);
        host.Probe.DeadLettered(order).Should().Be(0);
        host.Metrics.Count(DelayedRedeliveryMetricsRecorder.Deferred).Should().Be(0);
        host.ErrorLogs().Should().BeEmpty();
        (await host.InboxProcessedAtAsync(claimedId, Ct)).Should().BeNull();
    }

    [Fact]
    public async Task Consume_CopyPublishFailsThenOriginalRequeuedOnActiveClaim_RedeliversToLevelOneAndProcessesOnce()
    {
        // Timeline (inbox lock 10 s, level 15 s): t0 attempt 1 throws -> publishing the copy fails (seam) -> backoff
        // 2 s -> Nack(requeue); the original returns with the broker's redelivered flag before the claim expires
        // (t0 + 10 s) -> InboxClaimActiveException -> the copy of level 1 is published (the seam passes now) and
        // comes back ~15 s later, after the claim expired -> processed.
        var scenario = new DelayedRedeliveryScenario
        {
            Intervals = [RequeueLevel],
            InboxLockTimeout = TimeSpan.FromSeconds(10),
        };
        await using DelayedRedeliveryOutboxHost host = await StartAsync(scenario);
        Guid orderId = Guid.NewGuid();
        Guid messageId = Guid.NewGuid();

        RabbitMqTransportAdapter adapter = host.RabbitMqAdapter
            ?? throw new InvalidOperationException("The RabbitMQ adapter must be registered.");
        Func<CancellationToken, Task<IChannel>> original = adapter.CreateDelayedRedeliveryChannel;
        int failRemaining = 1;
        adapter.CreateDelayedRedeliveryChannel = ct =>
        {
            if (Volatile.Read(ref failRemaining) > 0 && Interlocked.Decrement(ref failRemaining) >= 0)
            {
                throw new BrokerUnreachableException(new IOException("publish connection down (test fault)"));
            }

            return original(ct);
        };

        await host.PublishOrderAsync(orderId, messageId, null, Ct);
        await WaitAsync(
            () => host.Metrics.Count(DelayedRedeliveryMetricsRecorder.Failed) >= 1,
            "the copy publication of the first attempt must fail");
        host.StartDispatcher();

        await WaitAsync(
            () => host.Probe.EffectsReceived(orderId) >= 1,
            "the copy of level 1 must be processed after the claim expired");
        await Task.Delay(TimeSpan.FromSeconds(17), Ct);

        host.Metrics.Count(DelayedRedeliveryMetricsRecorder.Failed).Should().BeGreaterThanOrEqualTo(1);
        host.Metrics.Count(DelayedRedeliveryMetricsRecorder.Failed, reason: "publish_error")
            .Should().BeGreaterThanOrEqualTo(1);
        host.Metrics
            .Count(DelayedRedeliveryMetricsRecorder.Scheduled, errorType: "InboxClaimActiveException", level: 1)
            .Should().Be(1);
        host.Metrics.Count(DelayedRedeliveryMetricsRecorder.Deferred).Should().Be(0);
        host.Probe.AttemptsOf(orderId).Should().Be(2, "the requeued original never reached the consumer");
        (string? Count, string? Deferrals) last = host.Probe.HeadersSeenBy(orderId)[^1];
        last.Count.Should().Be("1");
        (last.Deferrals is null or "0").Should().BeTrue("the copy of level 1 carries no deferrals");
        host.Probe.EffectsReceived(orderId).Should().Be(1);
        (await host.OutboxRowCountAsync(Ct)).Should().Be(1);
        (await host.InboxProcessedAtAsync(messageId, Ct)).Should().NotBeNull();
        host.Probe.DeadLettered(orderId).Should().Be(0);
    }

    [Fact]
    public async Task Consume_FreshDuplicateWithCounterZeroOnActiveClaim_AcksWithoutDeferral()
    {
        var scenario = new DelayedRedeliveryScenario
        {
            Intervals = [RequeueLevel],
            InboxLockTimeout = TimeSpan.FromSeconds(10),
        };
        await using DelayedRedeliveryOutboxHost host = await StartAsync(scenario);
        Guid orderId = Guid.NewGuid();
        Guid messageId = Guid.NewGuid();

        await host.InsertActiveInboxClaimAsync(messageId, Ct);
        await host.PublishOrderAsync(orderId, messageId, null, Ct);

        // Positive barrier first: the delivery must reach the inbox gate, otherwise the negatives below pass empty.
        await WaitAsync(
            () => host.Metrics.Count(DelayedRedeliveryMetricsRecorder.InboxDuplicates) == 1,
            "the delivery must reach the inbox gate and be acknowledged as a duplicate");
        await Task.Delay(TimeSpan.FromSeconds(3), Ct);

        host.Metrics.Count(DelayedRedeliveryMetricsRecorder.InboxDuplicates).Should().Be(1);
        host.Probe.AttemptsOf(orderId).Should().Be(0);
        host.Metrics.Count(DelayedRedeliveryMetricsRecorder.Deferred).Should().Be(0);
        host.Metrics.Count(DelayedRedeliveryMetricsRecorder.Scheduled).Should().Be(0);
        host.Probe.DeadLettered(orderId).Should().Be(0);
        (await host.InboxProcessedAtAsync(messageId, Ct)).Should().BeNull();
    }
}
