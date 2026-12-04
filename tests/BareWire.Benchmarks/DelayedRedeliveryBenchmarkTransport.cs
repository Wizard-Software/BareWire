using System.Threading.Channels;
using BareWire.Abstractions;
using BareWire.Abstractions.Topology;
using BareWire.Abstractions.Transport;

namespace BareWire.Benchmarks;

/// <summary>
/// A local, in-process <see cref="ITransportAdapter"/> fake that advertises delayed redelivery, so a
/// <c>ReceiveEndpointRunner</c> over it creates the redelivery stage. Settlements and redelivery requests are
/// counted; redelivered copies are looked up in a table built ahead of time, so nothing is built or parsed on the
/// measured path.
/// </summary>
/// <remarks>
/// Not registered anywhere outside the benchmark project and never packaged.
/// </remarks>
internal sealed class DelayedRedeliveryBenchmarkTransport : ITransportAdapter, IDelayedRedeliveryTransport
{
    private readonly Channel<InboundMessage> _consumeChannel;
    private readonly InboundMessage[][]? _copies;
    private readonly int _confirmDelayMs;
    private readonly TaskCompletionSource _allSettled = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private int _settledCount;
    private int _settleTarget = int.MaxValue;
    private int _redeliveryCount;

    /// <summary>Initializes a new instance of the <see cref="DelayedRedeliveryBenchmarkTransport"/> class.</summary>
    /// <param name="channelCapacity">
    /// The capacity of the consume channel; large enough to hold every original and every copy at once, so no
    /// writer ever waits.
    /// </param>
    /// <param name="confirmDelayMs">
    /// How long <see cref="RedeliverAsync"/> waits before the copy is accepted, simulating the broker confirm
    /// round trip; zero completes synchronously.
    /// </param>
    /// <param name="copies">
    /// Optional copies, indexed by <c>[level - 1][original delivery tag]</c>. When present, every accepted
    /// redelivery enqueues the matching copy; when <see langword="null"/> the redelivery is only counted.
    /// </param>
    internal DelayedRedeliveryBenchmarkTransport(int channelCapacity, int confirmDelayMs, InboundMessage[][]? copies)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(channelCapacity, 0);
        ArgumentOutOfRangeException.ThrowIfNegative(confirmDelayMs);

        _confirmDelayMs = confirmDelayMs;
        _copies = copies;
        _consumeChannel = Channel.CreateBounded<InboundMessage>(new BoundedChannelOptions(channelCapacity)
        {
            SingleReader = false,
            SingleWriter = false,
            FullMode = BoundedChannelFullMode.Wait,
        });
    }

    /// <inheritdoc />
    public string TransportName => "DelayedRedeliveryBenchmarkFake";

    /// <inheritdoc />
    public TransportCapabilities Capabilities => TransportCapabilities.DelayedRedelivery;

    /// <inheritdoc />
    public TimeSpan MaxDelay => TimeSpan.FromDays(1);

    /// <summary>Gets the number of settlements observed so far.</summary>
    internal int SettledCount => Volatile.Read(ref _settledCount);

    /// <summary>Gets the number of accepted redelivery requests so far.</summary>
    internal int RedeliveryCount => Volatile.Read(ref _redeliveryCount);

    /// <inheritdoc />
    public Task<IReadOnlyList<SendResult>> SendBatchAsync(
        IReadOnlyList<OutboundMessage> messages,
        CancellationToken cancellationToken = default)
        => throw new NotSupportedException("The delayed redelivery benchmark transport never publishes.");

    /// <inheritdoc />
    public IAsyncEnumerable<InboundMessage> ConsumeAsync(
        string endpointName,
        FlowControlOptions flowControl,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(endpointName);
        ArgumentNullException.ThrowIfNull(flowControl);

        return _consumeChannel.Reader.ReadAllAsync(cancellationToken);
    }

    /// <inheritdoc />
    public Task SettleAsync(
        SettlementAction action,
        InboundMessage message,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(message);

        int settled = Interlocked.Increment(ref _settledCount);
        if (settled >= Volatile.Read(ref _settleTarget))
        {
            _allSettled.TrySetResult();
        }

        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task DeployTopologyAsync(TopologyDeclaration topology, CancellationToken cancellationToken = default)
        => Task.CompletedTask;

    /// <inheritdoc />
    public ValueTask RedeliverAsync(
        InboundMessage message,
        int level,
        TimeSpan delay,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(message);

        Interlocked.Increment(ref _redeliveryCount);

        return _confirmDelayMs > 0
            ? RedeliverAfterConfirmDelayAsync(message, level, cancellationToken)
            : EnqueueCopy(message, level, cancellationToken);
    }

    /// <summary>Enqueues a pre-built message onto the consume channel before the runner starts.</summary>
    /// <param name="message">The message to enqueue.</param>
    /// <returns><see langword="false"/> when the channel is full.</returns>
    internal bool TryEnqueue(InboundMessage message)
    {
        ArgumentNullException.ThrowIfNull(message);
        return _consumeChannel.Writer.TryWrite(message);
    }

    /// <summary>
    /// Waits until at least <paramref name="count"/> settlements were observed, up to <paramref name="deadline"/>.
    /// </summary>
    /// <param name="count">The cumulative number of settlements to wait for.</param>
    /// <param name="deadline">The longest time to wait.</param>
    /// <param name="cancellationToken">A token that also stops the wait.</param>
    /// <exception cref="InvalidOperationException">
    /// The settlements were not observed in time (the benchmark then fails instead of reporting a truncated run), or
    /// the wait was already used once on this instance.
    /// </exception>
    internal async Task WaitForSettledAsync(int count, TimeSpan deadline, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(count);

        // A full fence pairs with the Interlocked.Increment in SettleAsync, so one side always sees the other.
        if (Interlocked.Exchange(ref _settleTarget, count) != int.MaxValue)
        {
            throw new InvalidOperationException(
                "WaitForSettledAsync supports a single wait per transport instance; create a new transport.");
        }

        if (Volatile.Read(ref _settledCount) >= count)
        {
            _allSettled.TrySetResult();
        }

        using CancellationTokenSource timeoutCts = new(deadline);
        using CancellationTokenSource linked =
            CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutCts.Token);

        try
        {
            await _allSettled.Task.WaitAsync(linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (timeoutCts.IsCancellationRequested)
        {
            throw new InvalidOperationException(
                $"Expected {count} settlement(s) within {deadline} but observed {SettledCount}.");
        }
    }

    private ValueTask EnqueueCopy(InboundMessage message, int level, CancellationToken cancellationToken)
    {
        if (_copies is null)
        {
            return ValueTask.CompletedTask;
        }

        InboundMessage copy = _copies[level - 1][(int)message.DeliveryTag];
        return _consumeChannel.Writer.TryWrite(copy)
            ? ValueTask.CompletedTask
            : _consumeChannel.Writer.WriteAsync(copy, cancellationToken);
    }

    private async ValueTask RedeliverAfterConfirmDelayAsync(
        InboundMessage message,
        int level,
        CancellationToken cancellationToken)
    {
        await Task.Delay(_confirmDelayMs, cancellationToken).ConfigureAwait(false);
        await EnqueueCopy(message, level, cancellationToken).ConfigureAwait(false);
    }
}
