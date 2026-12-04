using System.Buffers;
using System.Diagnostics.Metrics;
using System.Text;
using AwesomeAssertions;
using BareWire.Abstractions;
using BareWire.Abstractions.Configuration;
using BareWire.Abstractions.Exceptions;
using BareWire.Abstractions.Topology;
using BareWire.Abstractions.Transport;
using BareWire.Transport.InMemory;
using BareWire.Transport.InMemory.Configuration;
using BareWire.Transport.InMemory.Internal;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace BareWire.UnitTests.Transport.InMemory;

/// <summary>
/// Tests for <see cref="IDelayedRedeliveryTransport"/> on <see cref="InMemoryTransportAdapter"/>: counters
/// per level, the pending limit, ownership of the permit, the slot and the buffer on every exit path, the
/// requeue path after a failure to build the copy, and the diagnostics.
/// </summary>
public sealed class InMemoryDelayedRedeliveryTransportTests
{
    private const string BodyText = "body-secret-1";
    private const string HeaderSecret = "hdr-secret-9";
    private static readonly TimeSpan WaitTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan OneSecond = TimeSpan.FromSeconds(1);

    // ── Fixture ────────────────────────────────────────────────────────────────────────────────────

    private sealed class Fx : IDisposable
    {
        private readonly Meter? _meter;
        private readonly MeterListener? _listener;

        internal Fx(
            int maxPending = 2,
            bool dlx = false,
            int? maxRedeliveries = null,
            TimeProvider? redeliveryTime = null,
            Func<InMemoryHeaderSet, int, int, InMemoryHeaderSet>? headersFactory = null,
            bool withMeter = false)
        {
            var configurator = new InMemoryConfigurator();
            if (maxRedeliveries is { } mr)
            {
                configurator.MaxRedeliveries(mr);
            }

            configurator.ConfigureTopology(t =>
            {
                if (dlx)
                {
                    t.DeclareQueue("orders", true, false, q => q.DeadLetterExchange("dlx"));
                    t.DeclareExchange("dlx", ExchangeType.Fanout);
                    t.DeclareQueue("orders-dlq");
                    t.BindExchangeToQueue("dlx", "orders-dlq", string.Empty);
                }
                else
                {
                    t.DeclareQueue("orders");
                }

                t.DeclareQueue("other");
            });

            InMemoryTransportOptions options = configurator.Build();
            options.MaxPendingDelayedRedeliveries = maxPending;
            options.DelayedRedeliveryTimeProvider = redeliveryTime ?? Time;

            if (withMeter)
            {
                _meter = new Meter("test." + Guid.NewGuid().ToString("N"));
                _listener = new MeterListener();
                _listener.InstrumentPublished = (instrument, l) =>
                {
                    if (ReferenceEquals(instrument.Meter, _meter)
                        && instrument.Name == InMemoryTransportMetrics.RejectedCounterName)
                    {
                        l.EnableMeasurementEvents(instrument);
                    }
                };
                _listener.SetMeasurementEventCallback<long>((_, value, _, _) => Rejected.Add(value));
                _listener.Start();
            }

            Toggle = new ToggleRentObserver(Observer);
            Adapter = new InMemoryTransportAdapter(
                options,
                new InMemoryBroker(options),
                Logger,
                _meter,
                timeProvider: null,
                bufferPoolObserver: Toggle)
            {
                SettlementBudget = TimeSpan.Zero,
                DelayedRedeliveryHeadersFactory = headersFactory ?? InMemoryHeaderSet.CreateDelayedRedeliveryCopy,
            };
        }

        internal FakeTimeProvider Time { get; } = new();

        internal CountingBufferPoolObserver Observer { get; } = new();

        internal ToggleRentObserver Toggle { get; }

        internal CapturingLogger<InMemoryTransportAdapter> Logger { get; } = new();

        internal InMemoryTransportAdapter Adapter { get; }

        internal List<long> Rejected { get; } = [];

        internal InMemoryQueue Queue(string name)
        {
            Adapter.Broker.TryGetQueue(name, out InMemoryQueue? queue).Should().BeTrue();
            return queue!;
        }

        /// <summary>Releases a received message: capture the pooled buffer, dispose, then mark it returned.</summary>
        internal void Release(InboundMessage message)
        {
            byte[]? captured = message.PooledBuffer;
            message.Dispose();
            if (captured is not null)
            {
                Observer.MarkReturnedByMessage(captured);
            }
        }

        public void Dispose()
        {
            Adapter.Dispose();
            _listener?.Dispose();
            _meter?.Dispose();
        }
    }

    // ── Helpers ────────────────────────────────────────────────────────────────────────────────────

    private static void Enqueue(
        InMemoryQueue queue, string id, IReadOnlyDictionary<string, string>? extraHeaders = null)
    {
        queue.TryReserve().Should().Be(QueueReservationResult.Reserved);
        byte[] buffer = ArrayPool<byte>.Shared.Rent(32);
        int length = Encoding.UTF8.GetBytes(BodyText, buffer);
        var publisherHeaders = new Dictionary<string, string>
        {
            [InMemoryHeaderNames.MessageId] = id,
            ["x-secret"] = HeaderSecret,
        };
        if (extraHeaders is not null)
        {
            foreach (KeyValuePair<string, string> pair in extraHeaders)
            {
                publisherHeaders[pair.Key] = pair.Value;
            }
        }

        InMemoryHeaderSet headers = InMemoryHeaderSet.Stamp(publisherHeaders, string.Empty, queue.Name, string.Empty);
        queue.WriteReserved(new InMemoryDelivery(buffer, length, headers));
    }

    private static IAsyncEnumerator<InboundMessage> Consume(InMemoryTransportAdapter adapter, string queueName) =>
        adapter.ConsumeAsync(queueName, new FlowControlOptions(), TestContext.Current.CancellationToken)
            .GetAsyncEnumerator(TestContext.Current.CancellationToken);

    private static async Task<InboundMessage> NextAsync(IAsyncEnumerator<InboundMessage> enumerator)
    {
        (await enumerator.MoveNextAsync().AsTask().WaitAsync(WaitTimeout, TestContext.Current.CancellationToken))
            .Should().BeTrue();
        return enumerator.Current;
    }

    /// <summary>Publishes one message on "orders", consumes it and returns the pair (the enumerator must be kept alive).</summary>
    private static async Task<(InboundMessage Message, IAsyncEnumerator<InboundMessage> Enumerator)> ConsumeOneAsync(
        Fx fx, string id = "m1", IReadOnlyDictionary<string, string>? extraHeaders = null, string queue = "orders")
    {
        Enqueue(fx.Queue(queue), id, extraHeaders);
        IAsyncEnumerator<InboundMessage> enumerator = Consume(fx.Adapter, queue);
        return (await NextAsync(enumerator), enumerator);
    }

    private static ValueTask Redeliver(Fx fx, InboundMessage message, int level, TimeSpan delay, CancellationToken ct = default) =>
        fx.Adapter.RedeliverAsync(message, level, delay, ct == default ? TestContext.Current.CancellationToken : ct);

    /// <summary>Redelivers <paramref name="message"/>, releases it, fires the timer and receives the copy.</summary>
    private static async Task<InboundMessage> HopAsync(
        Fx fx, IAsyncEnumerator<InboundMessage> enumerator, InboundMessage message, int level)
    {
        await Redeliver(fx, message, level, OneSecond);
        fx.Release(message);
        fx.Time.Advance(OneSecond);
        return await NextAsync(enumerator);
    }

    private static async Task AckAndReleaseAsync(Fx fx, InboundMessage message)
    {
        await fx.Adapter.SettleAsync(SettlementAction.Ack, message);
        fx.Release(message);
    }

    private static void AssertNoLeak(CapturingLogger<InMemoryTransportAdapter> logger)
    {
        foreach (LogEntry entry in logger.Entries)
        {
            entry.Message.Should().NotContain(BodyText);
            entry.Message.Should().NotContain(HeaderSecret);
            foreach (KeyValuePair<string, object?> pair in entry.State)
            {
                (pair.Value?.ToString() ?? string.Empty).Should().NotContain(BodyText);
                (pair.Value?.ToString() ?? string.Empty).Should().NotContain(HeaderSecret);
            }
        }
    }

    private static void AssertClean(Fx fx)
    {
        fx.Observer.Outstanding.Should().Be(0);
        fx.Observer.Violations.Should().BeEmpty();
    }

    // ── Levels and counters ────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task RedeliverAsync_Level1_CopyArrivesAfterDelayWithCountOneAndNoRedeliveryCount()
    {
        using var fx = new Fx();
        (InboundMessage original, IAsyncEnumerator<InboundMessage> enumerator) = await ConsumeOneAsync(fx);
        await using IAsyncDisposable _ = enumerator;
        string originalId = original.MessageId;

        await Redeliver(fx, original, level: 1, TimeSpan.FromSeconds(10));
        await fx.Adapter.SettleAsync(SettlementAction.Ack, original); // no-op: the entry was already taken
        fx.Release(original);

        fx.Adapter.PendingDelayedRedeliveryCount.Should().Be(1);
        fx.Time.Advance(TimeSpan.FromSeconds(10));
        InboundMessage copy = await NextAsync(enumerator);

        copy.Headers[DelayedRedeliveryHeaders.Count].Should().Be("1");
        copy.Headers.ContainsKey(DelayedRedeliveryHeaders.Deferrals).Should().BeFalse();
        copy.Headers.ContainsKey(InMemoryHeaderNames.RedeliveryCount).Should().BeFalse(); // a first delivery
        copy.MessageId.Should().Be(originalId);
        Encoding.UTF8.GetString(copy.Body.ToArray()).Should().Be(BodyText);
        await AckAndReleaseAsync(fx, copy);
        fx.Queue("orders").Occupancy.Should().Be(0);
        AssertClean(fx);
    }

    [Fact]
    public async Task RedeliverAsync_NextLevel_ResetsDeferrals()
    {
        using var fx = new Fx();
        (InboundMessage original, IAsyncEnumerator<InboundMessage> enumerator) = await ConsumeOneAsync(fx);
        await using IAsyncDisposable _ = enumerator;

        InboundMessage c1 = await HopAsync(fx, enumerator, original, level: 1);
        InboundMessage c2 = await HopAsync(fx, enumerator, c1, level: 1);
        InboundMessage c3 = await HopAsync(fx, enumerator, c2, level: 1);
        c3.Headers[DelayedRedeliveryHeaders.Count].Should().Be("1");
        c3.Headers[DelayedRedeliveryHeaders.Deferrals].Should().Be("2");

        InboundMessage next = await HopAsync(fx, enumerator, c3, level: 2);

        next.Headers[DelayedRedeliveryHeaders.Count].Should().Be("2");
        next.Headers.ContainsKey(DelayedRedeliveryHeaders.Deferrals).Should().BeFalse();
        await AckAndReleaseAsync(fx, next);
        AssertClean(fx);
    }

    [Fact]
    public async Task RedeliverAsync_SameLevel_IncrementsDeferrals()
    {
        using var fx = new Fx();
        (InboundMessage original, IAsyncEnumerator<InboundMessage> enumerator) = await ConsumeOneAsync(fx);
        await using IAsyncDisposable _ = enumerator;

        InboundMessage atTwo = await HopAsync(fx, enumerator, original, level: 2);
        atTwo.Headers[DelayedRedeliveryHeaders.Count].Should().Be("2");
        atTwo.Headers.ContainsKey(DelayedRedeliveryHeaders.Deferrals).Should().BeFalse();

        InboundMessage first = await HopAsync(fx, enumerator, atTwo, level: 2);
        first.Headers[DelayedRedeliveryHeaders.Count].Should().Be("2");
        first.Headers[DelayedRedeliveryHeaders.Deferrals].Should().Be("1");

        InboundMessage second = await HopAsync(fx, enumerator, first, level: 2);
        second.Headers[DelayedRedeliveryHeaders.Count].Should().Be("2");
        second.Headers[DelayedRedeliveryHeaders.Deferrals].Should().Be("2");

        await AckAndReleaseAsync(fx, second);
        AssertClean(fx);
    }

    [Fact]
    public async Task RedeliverAsync_ZeroToOneOnRequeuedOriginal_StartsAtLevelOneWithoutDeferrals()
    {
        using var fx = new Fx();
        (InboundMessage original, IAsyncEnumerator<InboundMessage> enumerator) = await ConsumeOneAsync(fx);
        await using IAsyncDisposable _ = enumerator;
        await fx.Adapter.SettleAsync(SettlementAction.Requeue, original);
        fx.Release(original);
        InboundMessage requeued = await NextAsync(enumerator);
        requeued.Headers[InMemoryHeaderNames.RedeliveryCount].Should().Be("1");

        InboundMessage copy = await HopAsync(fx, enumerator, requeued, level: 1);

        copy.Headers[DelayedRedeliveryHeaders.Count].Should().Be("1");
        copy.Headers.ContainsKey(DelayedRedeliveryHeaders.Deferrals).Should().BeFalse();
        await AckAndReleaseAsync(fx, copy);
        AssertClean(fx);
    }

    [Fact]
    public async Task RedeliveredSignal_RequeuedDelivery_CarriesRedeliveryCountAboveZero_CopyDoesNot()
    {
        using var fx = new Fx();
        (InboundMessage first, IAsyncEnumerator<InboundMessage> enumerator) = await ConsumeOneAsync(fx);
        await using IAsyncDisposable _ = enumerator;
        first.Headers.ContainsKey(InMemoryHeaderNames.RedeliveryCount).Should().BeFalse();
        first.Headers.ContainsKey("BW-Redelivered").Should().BeFalse();

        await fx.Adapter.SettleAsync(SettlementAction.Requeue, first);
        fx.Release(first);
        InboundMessage requeued = await NextAsync(enumerator);
        requeued.Headers[InMemoryHeaderNames.RedeliveryCount].Should().Be("1");
        requeued.Headers.ContainsKey("BW-Redelivered").Should().BeFalse();

        InboundMessage copy = await HopAsync(fx, enumerator, requeued, level: 1);

        copy.Headers.ContainsKey(InMemoryHeaderNames.RedeliveryCount).Should().BeFalse();
        copy.Headers.ContainsKey("BW-Redelivered").Should().BeFalse();
        await AckAndReleaseAsync(fx, copy);
        AssertClean(fx);
    }

    [Fact]
    public async Task RedeliverAsync_CounterWrittenOnlyByTransport_PublisherValueIgnored()
    {
        using var fx = new Fx();
        var publisher = new Dictionary<string, string>
        {
            [DelayedRedeliveryHeaders.Count] = "5",
            [DelayedRedeliveryHeaders.Deferrals] = "7",
        };
        (InboundMessage original, IAsyncEnumerator<InboundMessage> enumerator) =
            await ConsumeOneAsync(fx, extraHeaders: publisher);
        await using IAsyncDisposable _ = enumerator;
        original.Headers.ContainsKey(DelayedRedeliveryHeaders.Count).Should().BeFalse(); // stripped by Stamp

        InboundMessage copy = await HopAsync(fx, enumerator, original, level: 1);

        copy.Headers[DelayedRedeliveryHeaders.Count].Should().Be("1");
        copy.Headers.ContainsKey(DelayedRedeliveryHeaders.Deferrals).Should().BeFalse();
        await AckAndReleaseAsync(fx, copy);
        AssertClean(fx);
    }

    [Fact]
    public async Task Reject_AfterLastLevel_DeadLettersCopyWithCountersPreserved()
    {
        using var fx = new Fx(dlx: true);
        (InboundMessage original, IAsyncEnumerator<InboundMessage> enumerator) = await ConsumeOneAsync(fx);
        await using IAsyncDisposable _ = enumerator;
        await using IAsyncDisposable dlqConsumerHolder = Consume(fx.Adapter, "orders-dlq");
        IAsyncEnumerator<InboundMessage> dlq = (IAsyncEnumerator<InboundMessage>)dlqConsumerHolder;

        InboundMessage copy = await HopAsync(fx, enumerator, original, level: 2);
        await fx.Adapter.SettleAsync(SettlementAction.Reject, copy);
        fx.Release(copy);

        InboundMessage dead = await NextAsync(dlq);
        dead.Headers[DelayedRedeliveryHeaders.Count].Should().Be("2");
        await AckAndReleaseAsync(fx, dead);
        AssertClean(fx);
    }

    [Fact]
    public async Task Requeue_OfCopy_PreservesCountersAndIncrementsRedeliveryCount()
    {
        using var fx = new Fx();
        (InboundMessage original, IAsyncEnumerator<InboundMessage> enumerator) = await ConsumeOneAsync(fx);
        await using IAsyncDisposable _ = enumerator;
        InboundMessage copy = await HopAsync(fx, enumerator, original, level: 1);

        await fx.Adapter.SettleAsync(SettlementAction.Requeue, copy);
        fx.Release(copy);
        InboundMessage requeued = await NextAsync(enumerator);

        requeued.Headers[DelayedRedeliveryHeaders.Count].Should().Be("1");
        requeued.Headers[InMemoryHeaderNames.RedeliveryCount].Should().Be("1");
        await AckAndReleaseAsync(fx, requeued);
        AssertClean(fx);
    }

    [Fact]
    public async Task ForwardingCopyHeadersToNewSend_DoesNotCarryCounters()
    {
        using var fx = new Fx();
        (InboundMessage original, IAsyncEnumerator<InboundMessage> enumerator) = await ConsumeOneAsync(fx);
        await using IAsyncDisposable _ = enumerator;
        InboundMessage copy = await HopAsync(fx, enumerator, original, level: 1);
        copy.Headers.ContainsKey(DelayedRedeliveryHeaders.Count).Should().BeTrue();
        var forwarded = new Dictionary<string, string>(copy.Headers) { ["BW-Exchange"] = string.Empty };
        string copyId = copy.MessageId;

        IReadOnlyList<SendResult> results = await fx.Adapter.SendBatchAsync(
            [new OutboundMessage("other", forwarded, Encoding.UTF8.GetBytes(BodyText), string.Empty)],
            TestContext.Current.CancellationToken);
        await AckAndReleaseAsync(fx, copy);

        results.Should().ContainSingle().Which.IsConfirmed.Should().BeTrue();
        await using IAsyncDisposable otherHolder = Consume(fx.Adapter, "other");
        InboundMessage sent = await NextAsync((IAsyncEnumerator<InboundMessage>)otherHolder);
        sent.MessageId.Should().Be(copyId);
        sent.Headers.ContainsKey(DelayedRedeliveryHeaders.Count).Should().BeFalse();
        sent.Headers.ContainsKey(DelayedRedeliveryHeaders.Deferrals).Should().BeFalse();
        await AckAndReleaseAsync(fx, sent);
        AssertClean(fx);
    }

    // ── Pending limit ──────────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task RedeliverAsync_WhenPendingLimitReached_WaitsUntilTimerFires()
    {
        using var fx = new Fx(maxPending: 1);
        (InboundMessage m1, IAsyncEnumerator<InboundMessage> enumerator) = await ConsumeOneAsync(fx, "m1");
        await using IAsyncDisposable _ = enumerator;
        Enqueue(fx.Queue("orders"), "m2");
        InboundMessage m2 = await NextAsync(enumerator);
        await Redeliver(fx, m1, 1, TimeSpan.FromSeconds(10));
        fx.Adapter.AvailableDelayedRedeliveryCapacity.Should().Be(0);

        Task second = Redeliver(fx, m2, 1, TimeSpan.FromSeconds(10)).AsTask();

        second.IsCompleted.Should().BeFalse();
        fx.Time.Advance(TimeSpan.FromSeconds(10)); // m1's copy fires and frees the permit
        await second.WaitAsync(WaitTimeout, TestContext.Current.CancellationToken);
        fx.Adapter.PendingDelayedRedeliveryCount.Should().Be(1);
        fx.Logger.Entries.Should().Contain(e => e.Level == LogLevel.Warning);

        fx.Release(m1);
        fx.Release(m2);
        fx.Time.Advance(TimeSpan.FromSeconds(10));
        await AckAndReleaseAsync(fx, await NextAsync(enumerator));
        await AckAndReleaseAsync(fx, await NextAsync(enumerator));
        AssertNoLeak(fx.Logger);
        AssertClean(fx);
    }

    [Fact]
    public async Task RedeliverAsync_CancelledWhileWaiting_ThrowsAndLeavesOriginalInFlight()
    {
        using var fx = new Fx(maxPending: 1);
        (InboundMessage m1, IAsyncEnumerator<InboundMessage> enumerator) = await ConsumeOneAsync(fx, "m1");
        await using IAsyncDisposable _ = enumerator;
        Enqueue(fx.Queue("orders"), "m2");
        InboundMessage m2 = await NextAsync(enumerator);
        await Redeliver(fx, m1, 1, TimeSpan.FromSeconds(10));
        using var cts = new CancellationTokenSource();
        Task waiting = fx.Adapter.RedeliverAsync(m2, 1, OneSecond, cts.Token).AsTask();

        await cts.CancelAsync();

        await FluentActions.Awaiting(() => waiting).Should().ThrowAsync<OperationCanceledException>();
        fx.Adapter.InFlight.Count.Should().Be(1); // m2 was never taken
        await fx.Adapter.SettleAsync(SettlementAction.Requeue, m2);
        fx.Release(m2);
        InboundMessage requeued = await NextAsync(enumerator);
        requeued.MessageId.Should().Be("m2");
        requeued.Headers[InMemoryHeaderNames.RedeliveryCount].Should().Be("1");

        fx.Release(m1);
        await AckAndReleaseAsync(fx, requeued);
        fx.Time.Advance(TimeSpan.FromSeconds(10));
        await AckAndReleaseAsync(fx, await NextAsync(enumerator));
        AssertClean(fx);
    }

    [Fact]
    public async Task RedeliverAsync_PendingLimitIsAdapterWide_EndpointAFillsLimitBlocksEndpointB()
    {
        using var fx = new Fx(maxPending: 1);
        (InboundMessage a, IAsyncEnumerator<InboundMessage> enumA) = await ConsumeOneAsync(fx, "ma", queue: "orders");
        await using IAsyncDisposable holderA = enumA;
        (InboundMessage b, IAsyncEnumerator<InboundMessage> enumB) = await ConsumeOneAsync(fx, "mb", queue: "other");
        await using IAsyncDisposable holderB = enumB;
        await Redeliver(fx, a, 1, TimeSpan.FromHours(1));
        using var cts = new CancellationTokenSource();
        Task blocked = fx.Adapter.RedeliverAsync(b, 1, OneSecond, cts.Token).AsTask();
        blocked.IsCompleted.Should().BeFalse();

        await cts.CancelAsync();

        await FluentActions.Awaiting(() => blocked).Should().ThrowAsync<OperationCanceledException>();
        await fx.Adapter.SettleAsync(SettlementAction.Requeue, b); // b's original was still in flight
        fx.Release(b);
        InboundMessage bAgain = await NextAsync(enumB);
        bAgain.Headers[InMemoryHeaderNames.RedeliveryCount].Should().Be("1");

        fx.Time.Advance(TimeSpan.FromHours(1)); // a's copy fires and frees the shared permit
        await Redeliver(fx, bAgain, 1, OneSecond).AsTask().WaitAsync(WaitTimeout, TestContext.Current.CancellationToken);
        fx.Release(bAgain);
        fx.Release(a);
        fx.Time.Advance(OneSecond);
        await AckAndReleaseAsync(fx, await NextAsync(enumA));
        await AckAndReleaseAsync(fx, await NextAsync(enumB));
        AssertClean(fx);
    }

    // ── Ownership: buffers, slots, permits ─────────────────────────────────────────────────────────

    [Fact]
    public async Task RedeliverAsync_EveryRentedBuffer_ReturnedExactlyOnce()
    {
        var fx = new Fx(dlx: true);
        try
        {
            // Levels, a deferral and the dead letter.
            (InboundMessage a, IAsyncEnumerator<InboundMessage> enumerator) = await ConsumeOneAsync(fx, "a");
            await using IAsyncDisposable _ = enumerator;
            await using IAsyncDisposable dlqHolder = Consume(fx.Adapter, "orders-dlq");
            InboundMessage a1 = await HopAsync(fx, enumerator, a, level: 1);
            InboundMessage a2 = await HopAsync(fx, enumerator, a1, level: 1);
            InboundMessage a3 = await HopAsync(fx, enumerator, a2, level: 2);
            await fx.Adapter.SettleAsync(SettlementAction.Reject, a3);
            fx.Release(a3);
            await AckAndReleaseAsync(fx, await NextAsync((IAsyncEnumerator<InboundMessage>)dlqHolder));

            // Cancellation while waiting, then the pending pair dropped by dispose.
            Enqueue(fx.Queue("orders"), "b1");
            Enqueue(fx.Queue("orders"), "b2");
            Enqueue(fx.Queue("orders"), "b3");
            InboundMessage b1 = await NextAsync(enumerator);
            InboundMessage b2 = await NextAsync(enumerator);
            InboundMessage b3 = await NextAsync(enumerator);
            await Redeliver(fx, b1, 1, TimeSpan.FromHours(1));
            await Redeliver(fx, b2, 1, TimeSpan.FromHours(1));
            using var cts = new CancellationTokenSource();
            Task waiting = fx.Adapter.RedeliverAsync(b3, 1, OneSecond, cts.Token).AsTask();
            await cts.CancelAsync();
            await FluentActions.Awaiting(() => waiting).Should().ThrowAsync<OperationCanceledException>();
            await fx.Adapter.SettleAsync(SettlementAction.Requeue, b3);
            fx.Release(b3);
            await AckAndReleaseAsync(fx, await NextAsync(enumerator));
            fx.Release(b1);
            fx.Release(b2);

            fx.Adapter.PendingDelayedRedeliveryCount.Should().Be(2);
            fx.Adapter.Dispose();

            fx.Adapter.PendingDelayedRedeliveryCount.Should().Be(0);
            fx.Adapter.AvailableDelayedRedeliveryCapacity.Should().Be(2);
            AssertClean(fx);
        }
        finally
        {
            fx.Dispose();
        }
    }

    [Theory]
    [InlineData("scheduled")]
    [InlineData("already-settled")]
    [InlineData("copy-fails")]
    [InlineData("scheduler-closed")]
    [InlineData("cancelled-while-waiting")]
    [InlineData("observer-throws-on-rent")]
    [InlineData("createtimer-fails")]
    [InlineData("change-fails")]
    [InlineData("change-throws-argument-out-of-range")]
    [InlineData("header-build-fails")]
    public async Task RedeliverAsync_EveryExitPath_LeavesFullPendingCapacity(string path)
    {
        Fx? holder = null;
        TimeProvider? redeliveryTime = path switch
        {
            "createtimer-fails" => new ThrowingCreateTimerTimeProvider(),
            "change-fails" => new ArmFailureTimeProvider(() => new InvalidOperationException("Simulated arming failure.")),
            "change-throws-argument-out-of-range" =>
                new ArmFailureTimeProvider(() => new ArgumentOutOfRangeException(null, "Simulated range failure.")),
            _ => null,
        };
        Func<InMemoryHeaderSet, int, int, InMemoryHeaderSet>? factory = path switch
        {
            "header-build-fails" => (_, _, _) => throw new InvalidOperationException("Simulated header build failure."),
            "scheduler-closed" => (h, c, d) =>
            {
                holder!.Adapter.Dispose(); // closes the redelivery scheduler before TrySchedule runs
                return InMemoryHeaderSet.CreateDelayedRedeliveryCopy(h, c, d);
            },
            _ => null,
        };
        using var fx = new Fx(maxPending: 2, redeliveryTime: redeliveryTime, headersFactory: factory);
        holder = fx;
        InMemoryQueue queue = fx.Queue("orders");
        (InboundMessage original, IAsyncEnumerator<InboundMessage> enumerator) = await ConsumeOneAsync(fx);
        await using IAsyncDisposable _ = enumerator;
        queue.Occupancy.Should().Be(1);
        int expectedOccupancyAfterCall;

        switch (path)
        {
            case "scheduled":
                await Redeliver(fx, original, 1, TimeSpan.FromSeconds(5));
                expectedOccupancyAfterCall = 1;
                queue.Occupancy.Should().Be(expectedOccupancyAfterCall);
                fx.Release(original);
                fx.Time.Advance(TimeSpan.FromSeconds(5));
                await AckAndReleaseAsync(fx, await NextAsync(enumerator));
                break;

            case "already-settled":
                await fx.Adapter.SettleAsync(SettlementAction.Ack, original);
                await Redeliver(fx, original, 1, OneSecond);
                expectedOccupancyAfterCall = 0;
                queue.Occupancy.Should().Be(expectedOccupancyAfterCall);
                fx.Release(original);
                break;

            case "copy-fails":
                fx.Release(original); // the body is gone, so TryCopy returns false
                await Redeliver(fx, original, 1, OneSecond);
                expectedOccupancyAfterCall = 0;
                queue.Occupancy.Should().Be(expectedOccupancyAfterCall);
                break;

            case "scheduler-closed":
                await Redeliver(fx, original, 1, OneSecond);
                expectedOccupancyAfterCall = 0;
                queue.Occupancy.Should().Be(expectedOccupancyAfterCall);
                fx.Release(original);
                break;

            case "cancelled-while-waiting":
            {
                Enqueue(queue, "f2");
                Enqueue(queue, "f3");
                InboundMessage f2 = await NextAsync(enumerator);
                InboundMessage f3 = await NextAsync(enumerator);
                await Redeliver(fx, original, 1, TimeSpan.FromHours(1));
                await Redeliver(fx, f2, 1, TimeSpan.FromHours(1));
                using var cts = new CancellationTokenSource();
                Task waiting = fx.Adapter.RedeliverAsync(f3, 1, OneSecond, cts.Token).AsTask();
                await cts.CancelAsync();
                await FluentActions.Awaiting(() => waiting).Should().ThrowAsync<OperationCanceledException>();
                await fx.Adapter.SettleAsync(SettlementAction.Requeue, f3);
                expectedOccupancyAfterCall = 3; // two pending copies + the requeued original
                queue.Occupancy.Should().Be(expectedOccupancyAfterCall);
                fx.Release(f3);
                fx.Time.Advance(TimeSpan.FromHours(1));
                for (int i = 0; i < 3; i++)
                {
                    await AckAndReleaseAsync(fx, await NextAsync(enumerator));
                }

                fx.Release(original);
                fx.Release(f2);
                break;
            }

            case "observer-throws-on-rent":
                fx.Toggle.ThrowOnNextRent = true;
                Exception? rentFailure = await Record.ExceptionAsync(async () => await Redeliver(fx, original, 1, OneSecond));
                fx.Toggle.ThrowOnNextRent = false;
                rentFailure.Should().BeOfType<InvalidOperationException>();
                expectedOccupancyAfterCall = 1; // the requeued copy holds the slot
                queue.Occupancy.Should().Be(expectedOccupancyAfterCall);
                fx.Release(original);
                await AckAndReleaseAsync(fx, await NextAsync(enumerator));
                break;

            case "header-build-fails":
                await FluentActions.Awaiting(() => Redeliver(fx, original, 1, OneSecond).AsTask())
                    .Should().ThrowAsync<InvalidOperationException>();
                expectedOccupancyAfterCall = 1; // the requeued copy keeps the slot
                queue.Occupancy.Should().Be(expectedOccupancyAfterCall);
                fx.Release(original);
                await AckAndReleaseAsync(fx, await NextAsync(enumerator));
                break;

            default: // createtimer-fails, change-fails, change-throws-argument-out-of-range
                Exception? thrown = await Record.ExceptionAsync(async () => await Redeliver(fx, original, 1, OneSecond));
                thrown.Should().NotBeNull();
                if (path == "change-throws-argument-out-of-range")
                {
                    thrown.Should().BeOfType<ArgumentOutOfRangeException>();
                }

                expectedOccupancyAfterCall = 0; // released once by the scheduler, never by the caller
                queue.Occupancy.Should().Be(expectedOccupancyAfterCall);
                fx.Observer.Returned.Should().Be(1); // the copy went back exactly once
                await fx.Adapter.SettleAsync(SettlementAction.Requeue, original); // no-op: already taken
                fx.Release(original);
                break;
        }

        fx.Adapter.AvailableDelayedRedeliveryCapacity.Should().Be(2); // never 1 (leak) and never 3 (double release)
        fx.Adapter.DelayedRedeliveryPermitInvariantViolationCount.Should().Be(0);
        queue.Occupancy.Should().Be(0);
        AssertClean(fx);
    }

    [Fact]
    public async Task RedeliverAsync_DisposeRacesArming_RetiresExactlyOnce()
    {
        Fx? holder = null;
        var racing = new DisposeOnCreateTimerTimeProvider(new FakeTimeProvider(), () => holder!.Adapter.Dispose());
        using var fx = new Fx(maxPending: 2, redeliveryTime: racing);
        holder = fx;
        (InboundMessage original, IAsyncEnumerator<InboundMessage> enumerator) = await ConsumeOneAsync(fx);
        await using IAsyncDisposable _ = enumerator;

        Exception? thrown = await Record.ExceptionAsync(async () => await Redeliver(fx, original, 1, OneSecond));

        thrown.Should().BeNull();
        fx.Release(original);
        fx.Adapter.AvailableDelayedRedeliveryCapacity.Should().Be(2);
        fx.Adapter.PendingDelayedRedeliveryCount.Should().Be(0);
        fx.Adapter.DelayedRedeliveryPermitInvariantViolationCount.Should().Be(0);
        fx.Observer.Returned.Should().Be(1);
        AssertClean(fx);
    }

    [Fact]
    public async Task RedeliverAsync_AlreadySettledMessage_IsNoOp()
    {
        using var fx = new Fx();
        (InboundMessage original, IAsyncEnumerator<InboundMessage> enumerator) = await ConsumeOneAsync(fx);
        await using IAsyncDisposable _ = enumerator;
        await fx.Adapter.SettleAsync(SettlementAction.Ack, original);

        await Redeliver(fx, original, 1, OneSecond);

        fx.Adapter.PendingDelayedRedeliveryCount.Should().Be(0);
        fx.Adapter.AvailableDelayedRedeliveryCapacity.Should().Be(2);
        fx.Queue("orders").Occupancy.Should().Be(0);
        fx.Observer.Rented.Should().Be(0);
        fx.Release(original);
        AssertClean(fx);
    }

    [Fact]
    public async Task Dispose_WithPendingRedelivery_DropsItAndReturnsBuffer()
    {
        var fx = new Fx();
        try
        {
            (InboundMessage original, IAsyncEnumerator<InboundMessage> enumerator) = await ConsumeOneAsync(fx);
            await using IAsyncDisposable _ = enumerator;
            await Redeliver(fx, original, 1, TimeSpan.FromMinutes(1));
            fx.Adapter.PendingDelayedRedeliveryCount.Should().Be(1);

            fx.Adapter.Dispose();

            fx.Adapter.DroppedOnShutdownCount.Should().Be(1);
            fx.Adapter.PendingDelayedRedeliveryCount.Should().Be(0);
            fx.Adapter.AvailableDelayedRedeliveryCapacity.Should().Be(2);
            fx.Observer.Returned.Should().Be(1);
            fx.Release(original);
            AssertClean(fx);
        }
        finally
        {
            fx.Dispose();
        }
    }

    // ── Failure to build the copy: the requeue path ────────────────────────────────────────────────

    [Fact]
    public async Task RedeliverAsync_HeaderBuildFails_RequeuesAtHeadAndRethrows()
    {
        using var fx = new Fx(
            withMeter: true, headersFactory: (_, _, _) => throw new InvalidOperationException("Simulated header failure."));
        (InboundMessage original, IAsyncEnumerator<InboundMessage> enumerator) = await ConsumeOneAsync(fx);
        await using IAsyncDisposable _ = enumerator;
        string id = original.MessageId;

        await FluentActions.Awaiting(() => Redeliver(fx, original, 1, OneSecond).AsTask())
            .Should().ThrowAsync<InvalidOperationException>();
        fx.Release(original);

        InboundMessage requeued = await NextAsync(enumerator);
        requeued.MessageId.Should().Be(id);
        requeued.Headers[InMemoryHeaderNames.RedeliveryCount].Should().Be("1");
        requeued.Headers.ContainsKey(DelayedRedeliveryHeaders.Count).Should().BeFalse();
        requeued.Headers.ContainsKey(DelayedRedeliveryHeaders.Deferrals).Should().BeFalse();
        fx.Adapter.PendingDelayedRedeliveryCount.Should().Be(0);
        fx.Logger.Entries.Should().ContainSingle(e => e.Level == LogLevel.Warning && e.Message.Contains("handed to the requeue path"));
        fx.Logger.Entries.Should().NotContain(e => e.Message.Contains("arming the timer failed"));
        fx.Logger.Entries.Should().NotContain(e => e.Message.Contains("the channel rejected the write"));
        fx.Logger.Entries.Should().NotContain(e => e.Message.Contains("timer callback failed"));
        fx.Rejected.Should().BeEmpty();
        AssertNoLeak(fx.Logger);
        await AckAndReleaseAsync(fx, requeued);
        AssertClean(fx);
    }

    [Fact]
    public async Task RedeliverAsync_HeaderBuildFailsAtMaxRedeliveriesWithoutDlx_DropIsRecordedBySettlement()
    {
        using var fx = new Fx(
            maxRedeliveries: 1, headersFactory: (_, _, _) => throw new InvalidOperationException("Simulated header failure."));
        (InboundMessage first, IAsyncEnumerator<InboundMessage> enumerator) = await ConsumeOneAsync(fx);
        await using IAsyncDisposable _ = enumerator;
        await fx.Adapter.SettleAsync(SettlementAction.Requeue, first);
        fx.Release(first);
        InboundMessage original = await NextAsync(enumerator); // RedeliveryCount == MaxRedeliveries

        await FluentActions.Awaiting(() => Redeliver(fx, original, 1, OneSecond).AsTask())
            .Should().ThrowAsync<InvalidOperationException>();
        fx.Release(original);

        fx.Adapter.SettlementDroppedCount(SettlementDropReason.MaxRedeliveries).Should().Be(1);
        LogEntry warning = fx.Logger.Entries.Single(e => e.Message.Contains("handed to the requeue path"));
        warning.Level.Should().Be(LogLevel.Warning);
        warning.Message.Should().NotContain("requeued");
        fx.Queue("orders").Occupancy.Should().Be(0);
        fx.Adapter.AvailableDelayedRedeliveryCapacity.Should().Be(2);
        AssertNoLeak(fx.Logger);
        AssertClean(fx);
    }

    [Fact]
    public async Task RedeliverAsync_HeaderBuildFailsAtMaxRedeliveries_DeadLettersInsteadOfRequeue()
    {
        using var fx = new Fx(
            dlx: true,
            maxRedeliveries: 1,
            headersFactory: (_, _, _) => throw new InvalidOperationException("Simulated header failure."));
        (InboundMessage first, IAsyncEnumerator<InboundMessage> enumerator) = await ConsumeOneAsync(fx);
        await using IAsyncDisposable _ = enumerator;
        await using IAsyncDisposable dlqHolder = Consume(fx.Adapter, "orders-dlq");
        string id = first.MessageId;
        await fx.Adapter.SettleAsync(SettlementAction.Requeue, first);
        fx.Release(first);
        InboundMessage original = await NextAsync(enumerator);

        await FluentActions.Awaiting(() => Redeliver(fx, original, 1, OneSecond).AsTask())
            .Should().ThrowAsync<InvalidOperationException>();
        fx.Release(original);

        fx.Queue("orders").Occupancy.Should().Be(0); // nothing at the head of the source queue
        InboundMessage dead = await NextAsync((IAsyncEnumerator<InboundMessage>)dlqHolder);
        dead.MessageId.Should().Be(id);
        await AckAndReleaseAsync(fx, dead);
        AssertClean(fx);
    }

    [Fact]
    public async Task RedeliverAsync_ObserverThrowsOnRent_RequeuesThroughSettlement()
    {
        using var fx = new Fx();
        (InboundMessage original, IAsyncEnumerator<InboundMessage> enumerator) = await ConsumeOneAsync(fx);
        await using IAsyncDisposable _ = enumerator;
        string id = original.MessageId;

        fx.Toggle.ThrowOnNextRent = true;
        Exception? thrown = await Record.ExceptionAsync(async () => await Redeliver(fx, original, 1, OneSecond));
        fx.Toggle.ThrowOnNextRent = false;
        fx.Release(original);

        thrown.Should().BeOfType<InvalidOperationException>();
        InboundMessage requeued = await NextAsync(enumerator);
        requeued.MessageId.Should().Be(id);
        requeued.Headers[InMemoryHeaderNames.RedeliveryCount].Should().Be("1");
        fx.Logger.Entries.Should().ContainSingle(e => e.Level == LogLevel.Warning && e.Message.Contains("handed to the requeue path"));
        fx.Logger.Entries.Should().NotContain(e => e.Message.Contains("arming the timer failed"));
        fx.Logger.Entries.Should().NotContain(e => e.Message.Contains("timer callback failed"));
        AssertNoLeak(fx.Logger);
        await AckAndReleaseAsync(fx, requeued);
        AssertClean(fx);
    }

    [Fact]
    public async Task RedeliverAsync_ArmingFails_RethrowsWithoutCallerCleanup()
    {
        using var fx = new Fx(redeliveryTime: new ThrowingCreateTimerTimeProvider());
        (InboundMessage original, IAsyncEnumerator<InboundMessage> enumerator) = await ConsumeOneAsync(fx);
        await using IAsyncDisposable _ = enumerator;

        await FluentActions.Awaiting(() => Redeliver(fx, original, 1, OneSecond).AsTask())
            .Should().ThrowAsync<InvalidOperationException>();

        fx.Queue("orders").Occupancy.Should().Be(0);
        fx.Observer.Rented.Should().Be(1);
        fx.Observer.Returned.Should().Be(1);
        fx.Adapter.AvailableDelayedRedeliveryCapacity.Should().Be(2);
        fx.Logger.Entries.Should().ContainSingle(e => e.Level == LogLevel.Error && e.Message.Contains("arming the timer failed"));
        await fx.Adapter.SettleAsync(SettlementAction.Requeue, original); // a no-op now
        fx.Release(original);
        fx.Queue("orders").Occupancy.Should().Be(0);
        fx.Adapter.InFlight.Count.Should().Be(0);
        AssertNoLeak(fx.Logger);
        AssertClean(fx);
    }

    // ── Health ─────────────────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task GetHealth_DelayedRedeliveryAtNinetyPercent_ReportsDegradedEntry()
    {
        using var fx = new Fx(maxPending: 10);
        for (int i = 0; i < 10; i++)
        {
            Enqueue(fx.Queue("orders"), "m" + i);
        }

        IAsyncEnumerator<InboundMessage> enumerator = Consume(fx.Adapter, "orders");
        await using IAsyncDisposable _ = enumerator;
        var messages = new List<InboundMessage>();
        for (int i = 0; i < 10; i++)
        {
            messages.Add(await NextAsync(enumerator));
        }

        for (int i = 0; i < 8; i++)
        {
            await Redeliver(fx, messages[i], 1, TimeSpan.FromMinutes(1));
        }

        BusHealthStatus below = fx.Adapter.GetHealth();
        below.Endpoints.Should().NotContain(e => e.EndpointName == "delayed-redelivery");
        below.Status.Should().Be(BusStatus.Healthy);

        await Redeliver(fx, messages[8], 1, TimeSpan.FromMinutes(1));

        BusHealthStatus atNinety = fx.Adapter.GetHealth();
        atNinety.Endpoints.Single(e => e.EndpointName == "delayed-redelivery").Status.Should().Be(BusStatus.Degraded);
        atNinety.Status.Should().Be(BusStatus.Degraded);

        fx.Time.Advance(TimeSpan.FromMinutes(1));

        BusHealthStatus after = fx.Adapter.GetHealth();
        after.Endpoints.Should().NotContain(e => e.EndpointName == "delayed-redelivery");
        after.Status.Should().Be(BusStatus.Healthy);
        foreach (InboundMessage message in messages)
        {
            fx.Release(message);
        }
    }

    // ── Arguments, constructor guard, options, clock ───────────────────────────────────────────────

    [Fact]
    public async Task RedeliverAsync_NullMessage_ThrowsArgumentNullException()
    {
        using var fx = new Fx();

        await FluentActions.Awaiting(() => fx.Adapter.RedeliverAsync(null!, 1, OneSecond, TestContext.Current.CancellationToken).AsTask())
            .Should().ThrowAsync<ArgumentNullException>();

        fx.Adapter.AvailableDelayedRedeliveryCapacity.Should().Be(2);
    }

    [Theory]
    [InlineData(0, 1000L, false)]
    [InlineData(1, -1L, false)]
    [InlineData(1, 0L, true)]
    public async Task RedeliverAsync_InvalidArguments_ThrowsBeforeClaiming(int level, long delayMilliseconds, bool aboveMax)
    {
        using var fx = new Fx();
        (InboundMessage original, IAsyncEnumerator<InboundMessage> enumerator) = await ConsumeOneAsync(fx);
        await using IAsyncDisposable _ = enumerator;
        TimeSpan delay = aboveMax
            ? fx.Adapter.MaxDelay + TimeSpan.FromTicks(1)
            : TimeSpan.FromMilliseconds(delayMilliseconds);

        await FluentActions.Awaiting(() => Redeliver(fx, original, level, delay).AsTask())
            .Should().ThrowAsync<ArgumentOutOfRangeException>();

        fx.Adapter.InFlight.Count.Should().Be(1); // never taken
        fx.Adapter.AvailableDelayedRedeliveryCapacity.Should().Be(2);
        await AckAndReleaseAsync(fx, original);
        AssertClean(fx);
    }

    [Fact]
    public async Task RedeliverAsync_DelayEqualToMaxDelay_ArmsAndDeliversAfterAdvance()
    {
        using var fx = new Fx();
        (InboundMessage original, IAsyncEnumerator<InboundMessage> enumerator) = await ConsumeOneAsync(fx);
        await using IAsyncDisposable _ = enumerator;
        TimeSpan max = fx.Adapter.MaxDelay;

        await Redeliver(fx, original, 1, max);
        fx.Release(original);

        fx.Adapter.PendingDelayedRedeliveryCount.Should().Be(1);
        fx.Time.Advance(max - TimeSpan.FromTicks(1));
        fx.Adapter.PendingDelayedRedeliveryCount.Should().Be(1);
        fx.Time.Advance(TimeSpan.FromTicks(1));
        InboundMessage copy = await NextAsync(enumerator);
        copy.Headers[DelayedRedeliveryHeaders.Count].Should().Be("1");
        await AckAndReleaseAsync(fx, copy);
        AssertClean(fx);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void Constructor_NonPositiveMaxPendingDelayedRedeliveries_ThrowsWithoutValidate(int limit)
    {
        var configurator = new InMemoryConfigurator();
        configurator.ConfigureTopology(t => t.DeclareQueue("orders"));
        InMemoryTransportOptions options = configurator.Build();
        options.MaxPendingDelayedRedeliveries = limit; // set after Build(): Validate() is never called on this path

        Action act = () => _ = new InMemoryTransportAdapter(options, new InMemoryBroker(options));

        act.Should().Throw<ArgumentOutOfRangeException>();
    }

    [Fact]
    public void Validate_NonPositiveMaxPendingDelayedRedeliveries_Throws()
    {
        var options = new InMemoryTransportOptions { MaxPendingDelayedRedeliveries = 0 };

        Action act = options.Validate;

        act.Should().Throw<BareWireConfigurationException>();
        new InMemoryTransportOptions().MaxPendingDelayedRedeliveries.Should().Be(1024);
    }

    [Fact]
    public void Constructor_DelayedRedeliveryTimeProviderSet_OnlyRedeliverySchedulerUsesIt()
    {
        var fake = new FakeTimeProvider();
        var configurator = new InMemoryConfigurator();
        configurator.ConfigureTopology(t => t.DeclareQueue("orders"));
        InMemoryTransportOptions options = configurator.Build();
        options.DelayedRedeliveryTimeProvider = fake;
        using var adapter = new InMemoryTransportAdapter(options, new InMemoryBroker(options));

        adapter.DelayedRedeliveryTimeProvider.Should().BeSameAs(fake);
        adapter.EffectiveTimeProvider.Should().BeSameAs(TimeProvider.System);
    }

    [Fact]
    public void Constructor_NoDelayedRedeliveryTimeProvider_RedeliverySchedulerUsesAdapterClock()
    {
        var configurator = new InMemoryConfigurator();
        configurator.ConfigureTopology(t => t.DeclareQueue("orders"));
        InMemoryTransportOptions options = configurator.Build();
        var own = new FakeTimeProvider();
        using var adapter = new InMemoryTransportAdapter(options, new InMemoryBroker(options), timeProvider: own);

        adapter.DelayedRedeliveryTimeProvider.Should().BeSameAs(own);
        adapter.Capabilities.Should().HaveFlag(TransportCapabilities.DelayedRedelivery);
        adapter.MaxDelay.Should().Be(InMemoryTransportOptions.MaxDeferDelay);
    }

    // ── Test doubles ───────────────────────────────────────────────────────────────────────────────

    private sealed class ThrowingCreateTimerTimeProvider : TimeProvider
    {
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) =>
            throw new InvalidOperationException("Simulated CreateTimer failure.");
    }

    private sealed class ArmFailureTimeProvider(Func<Exception> exceptionFactory) : TimeProvider
    {
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) =>
            new ArmFailureTimer(exceptionFactory);

        private sealed class ArmFailureTimer(Func<Exception> exceptionFactory) : ITimer
        {
            public bool Change(TimeSpan dueTime, TimeSpan period) => throw exceptionFactory();

            public void Dispose()
            {
            }

            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }

    /// <summary>Runs <c>onCreate</c> (disposing the adapter) inside the first <c>CreateTimer</c>, then returns a working timer.</summary>
    private sealed class DisposeOnCreateTimerTimeProvider(FakeTimeProvider inner, Action onCreate) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => inner.GetUtcNow();

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            onCreate();
            return inner.CreateTimer(callback, state, dueTime, period);
        }
    }

    /// <summary>
    /// Delegates to a <see cref="CountingBufferPoolObserver"/>; throws from <c>OnRented</c> ONCE (before
    /// delegating, so the rent is not counted) after <see cref="ThrowOnNextRent"/> was set, then disarms.
    /// </summary>
    internal sealed class ToggleRentObserver(CountingBufferPoolObserver inner) : IInMemoryBufferPoolObserver
    {
        internal volatile bool ThrowOnNextRent;

        public void OnRented(byte[] buffer)
        {
            if (ThrowOnNextRent)
            {
                ThrowOnNextRent = false;
                throw new InvalidOperationException("Simulated observer failure on rent.");
            }

            inner.OnRented(buffer);
        }

        public void OnReturned(byte[] buffer) => inner.OnReturned(buffer);
    }
}
