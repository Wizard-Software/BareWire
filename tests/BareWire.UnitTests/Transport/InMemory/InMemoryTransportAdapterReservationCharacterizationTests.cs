using AwesomeAssertions;
using BareWire.Abstractions;
using BareWire.Abstractions.Configuration;
using BareWire.Abstractions.Transport;
using BareWire.Transport.InMemory;
using BareWire.Transport.InMemory.Configuration;
using BareWire.Transport.InMemory.Internal;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace BareWire.UnitTests.Transport.InMemory;

/// <summary>
/// Characterization tests freezing slot reservation, <see cref="SettlementAction.Defer"/> through the
/// defer scheduler, full-queue rejection and pool-buffer accounting at the adapter level.
/// </summary>
public sealed class InMemoryTransportAdapterReservationCharacterizationTests
{
    private const string QueueName = "orders";

    private static readonly TimeSpan WaitTimeout = TimeSpan.FromSeconds(10);

    // Creates the adapter and declares the queue; settlement budget is zero so disposing an enumerator
    // never waits on the fake clock. Consumption is started by each test.
    private static InMemoryTransportAdapter Adapter(
        Action<IInMemoryConfigurator> configure, CountingBufferPoolObserver observer, TimeProvider timeProvider)
    {
        var c = new InMemoryConfigurator();
        configure(c);
        c.ConfigureTopology(t => t.DeclareQueue(QueueName));
        InMemoryTransportOptions o = c.Build();
        return new InMemoryTransportAdapter(
            o, new InMemoryBroker(o), timeProvider: timeProvider, bufferPoolObserver: observer)
        {
            SettlementBudget = TimeSpan.Zero,
        };
    }

    private static InMemoryQueue Queue(InMemoryTransportAdapter adapter, string name)
    {
        adapter.Broker.TryGetQueue(name, out InMemoryQueue? queue).Should().BeTrue();
        return queue!;
    }

    // A missing BW-Exchange header gives an immediate NoExchange rejection (the 10 s limit is only the
    // NextAsync timeout); an empty BW-Exchange routes through the default exchange straight to the queue.
    // The dictionary is Ordinal so casing variants of one key can coexist.
    private static OutboundMessage ToQueue(string queue, string id, IReadOnlyDictionary<string, string>? extra = null)
    {
        var headers = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["BW-Exchange"] = string.Empty,
            ["message-id"] = id,
        };

        if (extra is not null)
        {
            foreach (KeyValuePair<string, string> pair in extra)
            {
                headers[pair.Key] = pair.Value;
            }
        }

        return new OutboundMessage(queue, headers, new byte[8], string.Empty);
    }

    private static async Task<InboundMessage> NextAsync(IAsyncEnumerator<InboundMessage> enumerator)
    {
        (await enumerator.MoveNextAsync().AsTask().WaitAsync(WaitTimeout, TestContext.Current.CancellationToken))
            .Should().BeTrue();
        return enumerator.Current;
    }

    // Closes the ownership chain for a message-owned buffer; call right after SettleAsync for that message.
    private static void DisposeAndMark(InboundMessage message, CountingBufferPoolObserver observer)
    {
        byte[]? buffer = message.PooledBuffer;
        message.Dispose();
        message.PooledBuffer.Should().BeNull();
        if (buffer is not null)
        {
            observer.MarkReturnedByMessage(buffer);
        }
    }

    private static int CounterKeyCount(InboundMessage message) =>
        message.Headers.Keys.Count(k => string.Equals(
            k, InMemoryHeaderNames.RedeliveryCount, StringComparison.OrdinalIgnoreCase));

    private static void AssertBuffersSettled(CountingBufferPoolObserver observer)
    {
        observer.Outstanding.Should().Be(0);
        observer.Violations.Should().BeEmpty();
        observer.Returned.Should().Be(observer.Rented);
    }

    [Fact]
    public async Task SettleAsync_DeferTwiceThenAck_StampsIncrementingRedeliveryCountAndReturnsEveryBufferOnce()
    {
        var time = new FakeTimeProvider();
        var observer = new CountingBufferPoolObserver();
        using InMemoryTransportAdapter adapter = Adapter(c => c.EnableDefer(TimeSpan.FromSeconds(5)), observer, time);
        InMemoryQueue queue = Queue(adapter, QueueName);
        CancellationToken ct = TestContext.Current.CancellationToken;

        var spoofed = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["BW-RedeliveryCount"] = "99",
            ["bw-redeliverycount"] = "98",
        };
        IReadOnlyList<SendResult> sent = await adapter.SendBatchAsync([ToQueue(QueueName, "m1", spoofed)], ct);
        sent[0].IsConfirmed.Should().BeTrue();

        await using IAsyncEnumerator<InboundMessage> enumerator =
            adapter.ConsumeAsync(QueueName, new FlowControlOptions(), ct).GetAsyncEnumerator(ct);

        InboundMessage first = await NextAsync(enumerator);
        CounterKeyCount(first).Should().Be(0);
        string firstMessageId = first.MessageId;
        await adapter.SettleAsync(SettlementAction.Defer, first, ct);
        DisposeAndMark(first, observer); // immediately after SettleAsync, before any Advance

        adapter.PendingDeferCount.Should().Be(1);
        queue.Occupancy.Should().Be(1);

        time.Advance(TimeSpan.FromSeconds(5));
        InboundMessage second = await NextAsync(enumerator);
        CounterKeyCount(second).Should().Be(1);
        second.Headers[InMemoryHeaderNames.RedeliveryCount].Should().Be("1");
        second.MessageId.Should().Be(firstMessageId);
        await adapter.SettleAsync(SettlementAction.Defer, second, ct);
        DisposeAndMark(second, observer);

        adapter.PendingDeferCount.Should().Be(1);
        queue.Occupancy.Should().Be(1);

        time.Advance(TimeSpan.FromSeconds(5));
        InboundMessage third = await NextAsync(enumerator);
        CounterKeyCount(third).Should().Be(1);
        third.Headers[InMemoryHeaderNames.RedeliveryCount].Should().Be("2");
        third.MessageId.Should().Be(firstMessageId);
        await adapter.SettleAsync(SettlementAction.Ack, third, ct);
        DisposeAndMark(third, observer);

        queue.Occupancy.Should().Be(0);
        adapter.PendingDeferCount.Should().Be(0);
        AssertBuffersSettled(observer);
    }

    [Fact]
    public async Task SettleAsync_RequeueThenDefer_SharesOneRedeliveryCounterAcrossBothPaths()
    {
        var time = new FakeTimeProvider();
        var observer = new CountingBufferPoolObserver();
        using InMemoryTransportAdapter adapter = Adapter(
            c =>
            {
                c.EnableDefer(TimeSpan.FromSeconds(1));
                c.MaxRedeliveries(1);
            },
            observer,
            time);
        InMemoryQueue queue = Queue(adapter, QueueName);
        CancellationToken ct = TestContext.Current.CancellationToken;

        IReadOnlyList<SendResult> sent = await adapter.SendBatchAsync([ToQueue(QueueName, "m1")], ct);
        sent[0].IsConfirmed.Should().BeTrue();

        await using IAsyncEnumerator<InboundMessage> enumerator =
            adapter.ConsumeAsync(QueueName, new FlowControlOptions(), ct).GetAsyncEnumerator(ct);

        InboundMessage first = await NextAsync(enumerator);
        CounterKeyCount(first).Should().Be(0);
        string messageId = first.MessageId;
        await adapter.SettleAsync(SettlementAction.Requeue, first, ct);
        DisposeAndMark(first, observer);
        queue.Occupancy.Should().Be(1);

        InboundMessage second = await NextAsync(enumerator); // no time advance: requeue is immediate
        second.Headers[InMemoryHeaderNames.RedeliveryCount].Should().Be("1");
        second.MessageId.Should().Be(messageId);

        // Defer does not check MaxRedeliveries: at the limit it still schedules the redelivery.
        await adapter.SettleAsync(SettlementAction.Defer, second, ct);
        DisposeAndMark(second, observer);
        queue.Occupancy.Should().Be(1);
        adapter.PendingDeferCount.Should().Be(1);

        time.Advance(TimeSpan.FromSeconds(1));
        InboundMessage third = await NextAsync(enumerator);
        third.Headers[InMemoryHeaderNames.RedeliveryCount].Should().Be("2");
        third.MessageId.Should().Be(messageId);
        await adapter.SettleAsync(SettlementAction.Ack, third, ct);
        DisposeAndMark(third, observer);

        queue.Occupancy.Should().Be(0);
        AssertBuffersSettled(observer);
    }

    [Fact]
    public async Task SendBatchAsync_WhileDeferHoldsOnlySlot_RejectsWithoutRentingAndRedeliveryStillArrives()
    {
        var time = new FakeTimeProvider();
        var observer = new CountingBufferPoolObserver();
        using InMemoryTransportAdapter adapter = Adapter(
            c =>
            {
                c.QueueCapacity(1);
                // Zero timeout is mandatory: the sender's wait for a slot uses TimeProvider.System, so a
                // non-zero limit would wait in real time; zero rejects at once.
                c.SendTimeout(TimeSpan.Zero);
                c.EnableDefer(TimeSpan.FromSeconds(5));
            },
            observer,
            time);
        InMemoryQueue queue = Queue(adapter, QueueName);
        CancellationToken ct = TestContext.Current.CancellationToken;

        IReadOnlyList<SendResult> sent = await adapter.SendBatchAsync([ToQueue(QueueName, "m1")], ct);
        sent[0].IsConfirmed.Should().BeTrue();

        await using IAsyncEnumerator<InboundMessage> enumerator =
            adapter.ConsumeAsync(QueueName, new FlowControlOptions(), ct).GetAsyncEnumerator(ct);

        InboundMessage first = await NextAsync(enumerator);
        await adapter.SettleAsync(SettlementAction.Defer, first, ct);
        DisposeAndMark(first, observer);
        queue.Occupancy.Should().Be(1);

        int rentedBefore = observer.Rented;
        IReadOnlyList<SendResult> rejected = await adapter.SendBatchAsync([ToQueue(QueueName, "m2")], ct);

        rejected[0].IsConfirmed.Should().BeFalse();
        queue.IsLatched.Should().BeFalse();
        observer.Rented.Should().Be(rentedBefore);

        time.Advance(TimeSpan.FromSeconds(5));
        InboundMessage second = await NextAsync(enumerator);
        second.Headers[InMemoryHeaderNames.RedeliveryCount].Should().Be("1");
        await adapter.SettleAsync(SettlementAction.Ack, second, ct);
        DisposeAndMark(second, observer);

        queue.Occupancy.Should().Be(0);
        AssertBuffersSettled(observer);
    }

    [Fact]
    public async Task SendBatchAsync_ToFullQueueWithoutConsumer_LatchesRentsNoBufferAndDisposeReturnsQueuedBufferOnce()
    {
        var time = new FakeTimeProvider();
        var observer = new CountingBufferPoolObserver();
        InMemoryTransportAdapter adapter = Adapter(c => c.QueueCapacity(1), observer, time);
        InMemoryQueue queue = Queue(adapter, QueueName);
        CancellationToken ct = TestContext.Current.CancellationToken;

        // No consumer is started: with a full queue and no consumer the sender latches immediately instead
        // of waiting on TimeProvider.System.
        IReadOnlyList<SendResult> first = await adapter.SendBatchAsync([ToQueue(QueueName, "m1")], ct);
        first[0].IsConfirmed.Should().BeTrue();
        observer.Rented.Should().Be(1);

        IReadOnlyList<SendResult> second = await adapter.SendBatchAsync([ToQueue(QueueName, "m2")], ct);

        second[0].IsConfirmed.Should().BeFalse();
        queue.IsLatched.Should().BeTrue();
        observer.Rented.Should().Be(1);

        adapter.Dispose();

        observer.Returned.Should().Be(1);
        AssertBuffersSettled(observer);
    }
}
