using System.Buffers;
using System.Runtime.CompilerServices;
using BareWire.Abstractions.Transport;

namespace BareWire.Transport.InMemory.Internal;

/// <summary>
/// Runs one <see cref="InMemoryTransportAdapter.ConsumeAsync"/> call: reads deliveries from a single
/// <see cref="InMemoryQueue"/>, registers every delivery it hands out in the adapter's
/// <see cref="InMemoryDeliveryMap"/>, and, when its enumerator ends for any reason, puts the deliveries it
/// handed out and that were never settled back at the head of the queue — or, when the transport is
/// shutting down, drops them and releases their queue slots. This mirrors a RabbitMQ channel closing with
/// unacknowledged messages.
/// </summary>
/// <remarks>
/// <para>
/// <b>Buffer ownership.</b> The buffer of a handed-out delivery belongs to the <see cref="InboundMessage"/>
/// it was handed out in (its <c>Dispose</c> returns it to the pool); this runner and the delivery map never
/// return it. A requeued delivery therefore carries a copy of the body in a newly rented buffer. The body
/// is pinned before the map entry is claimed and the copy is taken only after the claim won, so a
/// concurrent <c>Dispose</c> of the message cannot take the buffer away between the claim and the copy
/// (the unpin returns it); when the claim loses (the delivery was settled concurrently) nothing is copied.
/// When the consume loop never disposes a message (for example a consumer cancelled while waiting for
/// credit), the original buffer is left to the garbage collector — a missed return, never a double return.
/// </para>
/// <para>
/// <b>At-least-once.</b> The consume loop may dispose this enumerator while messages it handed out are
/// still being processed (for example by per-key ordering lanes during a stop, or across a single-active
/// consumer handover). Those messages are requeued and may be processed twice; a late settlement of the
/// original finds no map entry and must be a no-op. A message the consume loop disposed without settling it
/// (its buffer already back in the pool, so it cannot be pinned) is detected and dropped with a warning
/// instead of being copied. Pinning the body (<see cref="InMemoryBodyCopier"/>) closes the race between the
/// two: a dispose that arrives while the body is pinned defers returning the buffer to the unpin, so the
/// copy never reads memory already back in the pool and never loses a message the consumer merely
/// finished with.
/// </para>
/// </remarks>
internal sealed class InMemoryQueueRunner
{
    private readonly InMemoryDeliveryMap _map;
    private readonly SemaphoreSlim? _singleActiveGate;
    private readonly CancellationToken _shutdownToken;
    private readonly InMemoryConsumeDiagnostics _diagnostics;
    private readonly InMemoryBufferPool _pool;
    private readonly TimeSpan _settlementBudget;
    private readonly Func<bool>? _isCallerProcessing;
    private readonly TimeProvider _timeProvider;
    private readonly IInMemoryRequeueClaimObserver? _requeueClaimObserver;
    private int _unsettledCount;

    /// <param name="queue">The queue to consume.</param>
    /// <param name="map">The adapter's delivery map.</param>
    /// <param name="singleActiveGate">
    /// The queue's single-active-consumer gate, or <see langword="null"/> when the queue has none. At most
    /// one runner holds the gate; the others wait on it in standby without counting as active consumers.
    /// </param>
    /// <param name="diagnostics">Reports deliveries dropped on shutdown.</param>
    /// <param name="pool">The pool this runner's requeue-on-abandon copies are rented from and returned to.</param>
    /// <param name="shutdownToken">Cancelled when the adapter shuts down.</param>
    /// <param name="settlementBudget">
    /// How long a stopping runner waits for deliveries it handed out to be settled; defaults to
    /// <see cref="InMemorySettlementDrain.Budget"/>.
    /// </param>
    /// <param name="isCallerProcessing">
    /// Reports whether the caller still works on a delivery; while it does, the runner waits longer than the budget.
    /// </param>
    /// <param name="timeProvider">The time source of the settlement wait; defaults to <see cref="TimeProvider.System"/>.</param>
    /// <param name="requeueClaimObserver">A test hook notified after a claimed delivery is about to be copied for requeueing; <see langword="null"/> in production.</param>
    internal InMemoryQueueRunner(
        InMemoryQueue queue,
        InMemoryDeliveryMap map,
        SemaphoreSlim? singleActiveGate,
        InMemoryConsumeDiagnostics diagnostics,
        InMemoryBufferPool pool,
        CancellationToken shutdownToken,
        TimeSpan? settlementBudget = null,
        Func<bool>? isCallerProcessing = null,
        TimeProvider? timeProvider = null,
        IInMemoryRequeueClaimObserver? requeueClaimObserver = null)
    {
        ArgumentNullException.ThrowIfNull(queue);
        ArgumentNullException.ThrowIfNull(map);
        ArgumentNullException.ThrowIfNull(diagnostics);
        ArgumentNullException.ThrowIfNull(pool);

        Queue = queue;
        _map = map;
        _singleActiveGate = singleActiveGate;
        _shutdownToken = shutdownToken;
        _diagnostics = diagnostics;
        _pool = pool;
        _settlementBudget = settlementBudget ?? InMemorySettlementDrain.Budget;
        _isCallerProcessing = isCallerProcessing;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _requeueClaimObserver = requeueClaimObserver;
    }

    /// <summary>Gets the number of deliveries this runner handed out that have not been settled or claimed yet.</summary>
    internal int UnsettledCount => Volatile.Read(ref _unsettledCount);

    /// <summary>Counts a delivery this runner handed out; called by the delivery map when the entry is added.</summary>
    internal void OnDeliveryAdded() => Interlocked.Increment(ref _unsettledCount);

    /// <summary>Uncounts a delivery of this runner; called by the delivery map on every successful removal.</summary>
    internal void OnDeliveryRemoved() => Interlocked.Decrement(ref _unsettledCount);

    /// <summary>Gets the queue this runner consumes.</summary>
    internal InMemoryQueue Queue { get; }

    /// <summary>
    /// Yields one <see cref="InboundMessage"/> per delivery read from <see cref="Queue"/>. Ends with an
    /// <see cref="OperationCanceledException"/> when <paramref name="cancellationToken"/> or the adapter's
    /// shutdown token is cancelled; ends immediately when the adapter has already shut down.
    /// </summary>
    internal async IAsyncEnumerable<InboundMessage> RunAsync(
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        if (_shutdownToken.IsCancellationRequested)
        {
            yield break;
        }

        CancellationTokenSource linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _shutdownToken);
        bool gateAcquired = false;
        try
        {
            if (_singleActiveGate is not null)
            {
                await _singleActiveGate.WaitAsync(linked.Token).ConfigureAwait(false);
                gateAcquired = true;
            }

            // stopToken = the caller's own, un-linked token: closes the CancelAsync LIFO-callback race
            // documented on InMemoryQueue.ReadAllAsync — a consumer registered on this same original
            // token can requeue its in-flight delivery and wake this reader before linked's own callback
            // has propagated the cancellation to it.
            await foreach (InMemoryDelivery delivery in Queue
                .ReadAllAsync(linked.Token, cancellationToken)
                .ConfigureAwait(false))
            {
                ulong deliveryTag = _map.NextTag();
                var message = new InboundMessage(
                    delivery.MessageId,
                    delivery.InboundHeaders,
                    new ReadOnlySequence<byte>(delivery.Body),
                    deliveryTag,
                    pooledBuffer: delivery.Buffer);
                _map.Add(deliveryTag, new InFlightDelivery(delivery, Queue, this, message));
                yield return message;
            }
        }
        finally
        {
            // Give a consumer that is still processing a handed-out delivery (for example a per-key lane that
            // finishes after the stop) the time to settle it before the delivery is requeued: a late
            // settlement of an already-released delivery is a no-op and the requeued copy would be processed
            // twice. Ends at once when nothing is outstanding or the adapter is being disposed. The
            // single-active gate is held for the wait, so the next standby consumer takes over only when the
            // deliveries in flight are settled or given up.
            try
            {
                await InMemorySettlementDrain.WaitForSettlementsAsync(
                    () => UnsettledCount, _isCallerProcessing, _settlementBudget, _timeProvider, _diagnostics,
                    Queue.Name, _shutdownToken)
                    .ConfigureAwait(false);
            }
            finally
            {
                try
                {
                    ReleaseUnsettled();
                }
                finally
                {
                    if (gateAcquired)
                    {
                        _singleActiveGate!.Release();
                    }

                    linked.Dispose();
                }
            }
        }
    }

    /// <summary>
    /// Claims every delivery this runner handed out and nobody settled, then either drops them (shutdown:
    /// release the queue slot, never the buffer) or requeues a copy of each at the head of the queue.
    /// </summary>
    private void ReleaseUnsettled()
    {
        List<KeyValuePair<ulong, InFlightDelivery>> owned = _map.SnapshotOwnedBy(this);
        if (owned.Count == 0)
        {
            return;
        }

        if (_shutdownToken.IsCancellationRequested)
        {
            int dropped = 0;
            foreach (KeyValuePair<ulong, InFlightDelivery> pair in owned)
            {
                if (_map.TryTake(pair.Key, out InFlightDelivery entry))
                {
                    entry.Queue.ReleaseSlot();
                    dropped++;
                }
            }

            _diagnostics.DeliveriesDroppedOnShutdown(Queue.Name, dropped);
            return;
        }

        var requeue = new List<InMemoryDelivery>(owned.Count);
        int disposedUnsettled = 0;
        foreach (KeyValuePair<ulong, InFlightDelivery> pair in owned)
        {
            // Consumers may still be processing (and disposing) messages on other threads, e.g. ordered lanes
            // that drain after this enumerator ends. The body is therefore pinned BEFORE the map entry is
            // claimed: a pinned message that is disposed concurrently keeps its buffer until the unpin below,
            // so once this runner wins the claim the copy can always be made — a lane's late Requeue
            // settlement finds no entry (a no-op) and its Dispose cannot take the buffer away.
            InboundMessage message = pair.Value.Message;
            if (!message.TryPinPooledBuffer())
            {
                // Disposed, or pinned by a settlement. A settlement pins only AFTER winning _map.TryTake, so an
                // entry that is still in the map here belongs to a message its consumer disposed without
                // settling: claim it and free its slot instead of copying a body that is no longer readable.
                // Losing the claim means a settlement owns the delivery and its slot.
                if (_map.TryTake(pair.Key, out _))
                {
                    Queue.ReleaseSlot();
                    disposedUnsettled++;
                }

                continue;
            }

            try
            {
                // Taking the entry makes a concurrent settlement a no-op; losing the race means the delivery
                // was settled and its message owns the buffer as usual.
                if (!_map.TryTake(pair.Key, out InFlightDelivery entry))
                {
                    continue;
                }

                _requeueClaimObserver?.OnRequeueClaimed(message);

                byte[] copy = InMemoryBodyCopier.CopyPinned(entry, _pool);
                InMemoryDelivery delivery = entry.Delivery;
                requeue.Add(delivery.CreateRedelivery(copy, delivery.Length));
            }
            finally
            {
                message.UnpinPooledBuffer();
            }
        }

        _diagnostics.DeliveriesDisposedUnsettled(Queue.Name, disposedUnsettled);

        // The adapter may have started shutting down while the copies were taken: drop instead of requeueing,
        // so nothing is put back on a queue of a disposed adapter.
        if (_shutdownToken.IsCancellationRequested)
        {
            foreach (InMemoryDelivery copied in requeue)
            {
                Queue.ReleaseSlot();
                _pool.Return(copied.Buffer);
            }

            _diagnostics.DeliveriesDroppedOnShutdown(Queue.Name, requeue.Count);
            return;
        }

        Queue.RequeueAtHead(requeue);
    }
}
