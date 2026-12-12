using System.Threading.Channels;
using System.Threading.Tasks.Sources;
using BareWire.Abstractions.Transport;

namespace BareWire.Bus;

// Wait mode: writers that find the outgoing channel full queue here, in arrival order, instead of inside the channel.
// The channel itself only ever accepts a message through TryWrite, so a message either is in the channel / the
// publisher loop's batch (accepted for sending; a send that fails for good still loses it) or is not (and the caller
// gets an exception). No write is ever abandoned: a cancelled writer is unlinked from the queue under the lock and its
// accounting is rolled back on the spot.
internal sealed partial class BareWireBus
{
    // Guards the waiter list. Held only for list operations and non-blocking channel calls: one TryWrite in
    // WriteBlocked, a TryWrite/TryRead loop bounded by the batch size in AdmitBlockedWriters. Waiters are always
    // completed outside it.
    private readonly Lock _waitLock = new();
    private BlockedWriter? _waitHead;
    private BlockedWriter? _waitTail;

    // Number of queued waiters, plus the slow-path writer that is about to look at the channel. No wake-up is lost
    // because of the order: a writer increments it BEFORE its last TryWrite, the publisher loop reads it AFTER its
    // TryRead, both with a full fence. A loop that reads 0 therefore precedes that TryWrite, which finds room (or a
    // channel that others have filled again, so the loop comes back); a loop that reads more than 0 takes the lock
    // and admits the writer. Also read by the fast path: non-zero means do not overtake the queue.
    private int _waiterCount;

    // Waiters taken off the queue by the publisher loop, completed after the lock is released. Loop-owned.
    private readonly List<BlockedWriter> _admitted = [];

    // For tests, like PendingBytes.
    internal int BlockedWriterCount => Volatile.Read(ref _waiterCount);

    // Slow path of a write that found the channel full (or completed). The queue is FIFO: a writer only tries the
    // channel itself when nobody is queued.
    private ValueTask<bool> WriteBlocked(
        ChannelWriter<OutboundMessage> writer,
        OutboundMessage outbound,
        bool trackedResponse,
        string metricEndpoint,
        string messageType,
        CancellationToken cancellationToken)
    {
        BlockedWriter? waiter = null;
        bool closed;
        bool written = false;

        lock (_waitLock)
        {
            closed = _disposed;
            if (!closed)
            {
                Interlocked.Increment(ref _waiterCount);
                if (_waitHead is null && writer.TryWrite(outbound))
                {
                    Interlocked.Decrement(ref _waiterCount);
                    written = true;
                }
                else
                {
                    // DisposeAsync sets _disposed and then takes the lock to fail the queue, so a writer that joins
                    // here is always found by it.
                    waiter = new BlockedWriter(this, outbound, trackedResponse, cancellationToken);
                    Enqueue(waiter);
                }
            }
        }

        if (written)
            return new ValueTask<bool>(CompleteOutboundWrite(outbound, metricEndpoint, messageType));

        if (closed)
        {
            // The channel is completed: the message never entered it.
            RollbackRefusedWrite(outbound, trackedResponse);
            return ValueTask.FromException<bool>(new ChannelClosedException());
        }

        // Registered after the enqueue and outside the lock: an already-cancelled token runs the callback inline,
        // and the callback takes the lock.
        return waiter!.Arm();
    }

    private void Enqueue(BlockedWriter waiter)
    {
        waiter.Linked = true;
        waiter.Prev = _waitTail;
        if (_waitTail is null)
            _waitHead = waiter;
        else
            _waitTail.Next = waiter;

        _waitTail = waiter;
    }

    // Caller holds _waitLock and has checked waiter.Linked.
    private void Unlink(BlockedWriter waiter)
    {
        if (waiter.Prev is null)
            _waitHead = waiter.Next;
        else
            waiter.Prev.Next = waiter.Next;

        if (waiter.Next is null)
            _waitTail = waiter.Prev;
        else
            waiter.Next.Prev = waiter.Prev;

        waiter.Prev = null;
        waiter.Next = null;
        waiter.Linked = false;
        Interlocked.Decrement(ref _waiterCount);
    }

    // Publisher loop, after it has read the channel empty or filled the batch. Moves queued writers' messages, in
    // order, into the channel slots it has freed and reads them on into the batch, so a batch fills up to maxBatchSize.
    // On return the queue is empty or the channel is full, so WaitToReadAsync cannot sleep on a queued writer. Every
    // message passes through the channel: putting one straight into the batch could overtake a message the same caller
    // wrote to the channel after the loop had read it empty.
    private void AdmitBlockedWriters(List<OutboundMessage> batch, int maxBatchSize)
    {
        // Full fence: pairs with the Interlocked.Increment in WriteBlocked (see _waiterCount).
        if (Interlocked.CompareExchange(ref _waiterCount, 0, 0) == 0)
            return;

        lock (_waitLock)
        {
            while (_waitHead is { } head)
            {
                if (_outgoingChannel.Writer.TryWrite(head.Message))
                {
                    Unlink(head);
                    _admitted.Add(head);
                }
                else if (batch.Count < maxBatchSize && _outgoingChannel.Reader.TryRead(out OutboundMessage? next))
                {
                    batch.Add(next);
                }
                else
                {
                    break;
                }
            }

            while (batch.Count < maxBatchSize && _outgoingChannel.Reader.TryRead(out OutboundMessage? msg))
                batch.Add(msg);
        }

        foreach (BlockedWriter admitted in _admitted)
            admitted.Complete();

        _admitted.Clear();
    }

    // DisposeAsync, after _disposed is set and before the channel is completed. WriteBlocked reads _disposed under the
    // lock, so no writer can join the queue once this has emptied it.
    private void FailBlockedWriters()
    {
        List<BlockedWriter>? failed = null;

        lock (_waitLock)
        {
            while (_waitHead is { } head)
            {
                Unlink(head);
                (failed ??= []).Add(head);
            }
        }

        if (failed is null)
            return;

        foreach (BlockedWriter waiter in failed)
            waiter.Fail(new ChannelClosedException());
    }

    // One blocked write. Completes with true when the loop has accepted the message for sending, which does not promise
    // delivery, or with an exception after the rollback when the write was cancelled or the bus closed.
    private sealed class BlockedWriter : IValueTaskSource<bool>
    {
        private readonly BareWireBus _bus;
        private readonly bool _trackedResponse;
        private readonly CancellationToken _cancellationToken;
        private ManualResetValueTaskSourceCore<bool> _core = new() { RunContinuationsAsynchronously = true };
        private CancellationTokenRegistration _registration;

        // Guarded by _bus._waitLock.
        internal BlockedWriter? Prev;
        internal BlockedWriter? Next;
        internal bool Linked;

        internal BlockedWriter(
            BareWireBus bus, OutboundMessage message, bool trackedResponse, CancellationToken cancellationToken)
        {
            _bus = bus;
            Message = message;
            _trackedResponse = trackedResponse;
            _cancellationToken = cancellationToken;
        }

        internal OutboundMessage Message { get; }

        internal ValueTask<bool> Arm()
        {
            if (_cancellationToken.CanBeCanceled)
            {
                _registration = _cancellationToken.UnsafeRegister(
                    static state => ((BlockedWriter)state!).OnCancelled(), this);
            }

            return new ValueTask<bool>(this, _core.Version);
        }

        // The loop has taken the message out of the queue.
        internal void Complete() => _core.SetResult(true);

        // The write was cancelled or the bus closed; the node is already unlinked.
        internal void Fail(Exception exception)
        {
            try
            {
                _bus.RollbackRefusedWrite(Message, _trackedResponse);
            }
            catch (Exception ex)
            {
                // Instrumentation failed: surface it to the caller rather than leave the write hanging.
                exception = ex;
            }

            _core.SetException(exception);
        }

        private void OnCancelled()
        {
            lock (_bus._waitLock)
            {
                // Already taken by the loop or failed by DisposeAsync: the write is no longer ours to cancel.
                if (!Linked)
                    return;

                _bus.Unlink(this);
            }

            // Unlinked under the lock: the loop can no longer read the message, so the caller may reuse its buffer.
            Fail(new OperationCanceledException(_cancellationToken));
        }

        public ValueTaskSourceStatus GetStatus(short token) => _core.GetStatus(token);

        public void OnCompleted(
            Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags)
            => _core.OnCompleted(continuation, state, token, flags);

        public bool GetResult(short token)
        {
            try
            {
                return _core.GetResult(token);
            }
            finally
            {
                // A long-lived token must not keep the node. Waits for a cancellation callback that is still running.
                _registration.Dispose();
            }
        }
    }
}
