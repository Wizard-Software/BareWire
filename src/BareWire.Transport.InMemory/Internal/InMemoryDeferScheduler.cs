using System.Collections.Concurrent;

namespace BareWire.Transport.InMemory.Internal;

/// <summary>
/// Schedules a deferred redelivery — a copy of a settled delivery, written back to its own queue's
/// already-reserved slot after a delay — for the in-memory transport's opt-in <c>Defer</c> settlement
/// action and for delayed redelivery. The adapter owns up to two instances: the <c>Defer</c> one, created
/// only when <see cref="InMemoryTransportOptions.DeferEnabled"/> is on and unbounded, and the delayed
/// redelivery one, which is bounded by a pending limit (see <see cref="WaitForPendingCapacityAsync"/>).
/// </summary>
/// <remarks>
/// <para>
/// <b>Ownership transfer.</b> A successful <see cref="TrySchedule"/> call transfers ownership of
/// <c>redelivery</c> (and the queue slot it already holds) to this scheduler: from that point on, exactly
/// one of three paths retires it — the timer callback (writes it, or drops it if this scheduler was
/// disposed in the meantime), or <see cref="Dispose"/>'s own sweep (drops every entry still pending). A
/// <c>TryRemove</c> on the same key of the internal pending-entry dictionary makes whichever of those two
/// runs first the single winner; the loser does nothing further for that entry. <see cref="TrySchedule"/>
/// only returns <see langword="false"/> — leaving the queue slot and the copy to the CALLER to release and
/// return — when this scheduler was already disposed before it created any entry at all, so nothing here
/// could possibly claim it later.
/// </para>
/// <para>
/// <b>Timer ordering.</b> Each entry's <see cref="ITimer"/> is created with an infinite due time FIRST, the
/// entry is added to the pending map SECOND, and only THEN is the timer armed with the real delay — so the
/// callback can never fire before the entry it looks up actually exists. A re-check of the disposed flag
/// immediately after the add (and before arming) closes the one remaining race: a concurrent
/// <see cref="Dispose"/> that already took its cleanup sweep before this entry existed would otherwise
/// never come back for it.
/// </para>
/// <para>
/// <b>The callback never throws.</b> The expected failure is the target queue's channel rejecting the
/// write (an invariant violation, since the redelivery already holds a reserved slot):
/// <see cref="InMemoryQueue.TryWriteReserved"/> returns <see langword="false"/>, the failure is logged at
/// <see cref="Microsoft.Extensions.Logging.LogLevel.Error"/> and the delivery is dropped (slot released,
/// buffer returned). Any other exception is reported as an unexpected callback failure: when it comes from
/// before the write the entry is rolled back, when it comes out of the write itself the channel already
/// owns the element (a late write dropped on a closed queue), so nothing is rolled back a second time.
/// </para>
/// <para>
/// <b>Pending limit.</b> A bounded instance guards its pending entries with a permit per entry. The caller
/// of <see cref="TrySchedule"/> holds a permit acquired through <see cref="WaitForPendingCapacityAsync"/>;
/// a successful call hands it to the entry, and it is given back exactly once — through one private helper,
/// called explicitly at every place an accepted entry is retired.
/// </para>
/// </remarks>
internal sealed class InMemoryDeferScheduler : IDisposable
{
    private readonly TimeProvider _timeProvider;
    private readonly InMemoryBufferPool _pool;
    private readonly InMemoryConsumeDiagnostics _diagnostics;
    private readonly ConcurrentDictionary<long, Pending> _pending = new();
    private readonly int _maxPending;

    // null when unbounded (maxPending == 0): no semaphore, no waiting. Never disposed — it exposes no wait
    // handle, so a waiter at dispose time is never faulted with ObjectDisposedException.
    private readonly SemaphoreSlim? _permits;
    private long _nextId;
    private int _disposed;
    private int _permitInvariantViolations;

    /// <param name="timeProvider">The time source the deferral timers are created from.</param>
    /// <param name="pool">The pool a dropped redelivery's buffer is returned to.</param>
    /// <param name="diagnostics">Reports deliveries dropped on shutdown and deferred-redelivery failures.</param>
    /// <param name="maxPending">
    /// The most entries that may be pending at once; <c>0</c> (the default, used by the <c>Defer</c> path)
    /// means unbounded.
    /// </param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="maxPending"/> is negative.</exception>
    internal InMemoryDeferScheduler(
        TimeProvider timeProvider, InMemoryBufferPool pool, InMemoryConsumeDiagnostics diagnostics, int maxPending = 0)
    {
        ArgumentNullException.ThrowIfNull(timeProvider);
        ArgumentNullException.ThrowIfNull(pool);
        ArgumentNullException.ThrowIfNull(diagnostics);
        ArgumentOutOfRangeException.ThrowIfNegative(maxPending);

        _timeProvider = timeProvider;
        _pool = pool;
        _diagnostics = diagnostics;
        _maxPending = maxPending;
        _permits = maxPending > 0 ? new SemaphoreSlim(maxPending, maxPending) : null;
    }

    /// <summary>Gets the number of deferred redeliveries currently pending. A test hook.</summary>
    internal int PendingCount => _pending.Count;

    /// <summary>
    /// Gets the clock this scheduler really arms its timers with — the adapter's test hook reads this, never
    /// a copy.
    /// </summary>
    internal TimeProvider TimeProvider => _timeProvider;

    /// <summary>
    /// Gets the number of permits currently available (<c>maxPending</c> when nothing is pending), or
    /// <c>-1</c> when this instance is unbounded. A test hook.
    /// </summary>
    internal int AvailablePendingCapacity => _permits?.CurrentCount ?? -1;

    /// <summary>
    /// Gets the number of times <see cref="RetirePermit"/> found the semaphore already full — the
    /// <see cref="TrySchedule"/> permit precondition was violated by a caller. Counted, never escalated. A
    /// test hook.
    /// </summary>
    internal int PermitInvariantViolationCount => Volatile.Read(ref _permitInvariantViolations);

    /// <summary>
    /// Waits for room below the pending limit and takes one permit; completes synchronously when room
    /// exists, and immediately when this instance is unbounded. When the wait cannot complete synchronously
    /// it first writes the throttled capacity warning. The wait honours ONLY
    /// <paramref name="cancellationToken"/> — the caller must pass a token that is cancelled when its
    /// endpoint stops.
    /// </summary>
    /// <param name="cancellationToken">Cancels the wait; nothing is acquired when it is cancelled.</param>
    /// <returns>A task that completes once a permit is held by the caller.</returns>
    internal Task WaitForPendingCapacityAsync(CancellationToken cancellationToken)
    {
        SemaphoreSlim? permits = _permits;
        if (permits is null)
        {
            return Task.CompletedTask;
        }

        if (cancellationToken.IsCancellationRequested)
        {
            return Task.FromCanceled(cancellationToken);
        }

        if (permits.Wait(0, cancellationToken))
        {
            return Task.CompletedTask;
        }

        _diagnostics.DelayedRedeliveryCapacityExhausted(_maxPending);
        return permits.WaitAsync(cancellationToken);
    }

    /// <summary>
    /// Gives back a permit acquired by <see cref="WaitForPendingCapacityAsync"/> that never became a
    /// pending entry (<see cref="TrySchedule"/> returned <see langword="false"/>, or the caller gave up
    /// before scheduling). A no-op when unbounded.
    /// </summary>
    internal void ReleasePendingCapacity() => RetirePermit();

    /// <summary>
    /// Schedules <paramref name="redelivery"/> to be written back to <paramref name="queue"/> — which
    /// <paramref name="redelivery"/> already holds a reserved slot on — after <paramref name="delay"/>.
    /// </summary>
    /// <param name="queue">The queue <paramref name="redelivery"/> will be written back to.</param>
    /// <param name="redelivery">
    /// The redelivery to write back. MUST already hold a reserved slot on <paramref name="queue"/> (the
    /// same slot the original delivery held).
    /// </param>
    /// <param name="delay">
    /// The delay before the redelivery is written back. Must not be negative nor greater than
    /// <see cref="InMemoryTransportOptions.MaxDeferDelay"/>.
    /// </param>
    /// <returns>
    /// <see langword="true"/> when ownership of <paramref name="redelivery"/> was transferred to this
    /// scheduler — see this type's remarks; the caller must not touch the queue slot or the buffer again.
    /// <see langword="false"/> when this scheduler was already disposed and never took ownership at all —
    /// the caller must release the slot and return the buffer itself.
    /// </returns>
    /// <exception cref="ArgumentNullException"><paramref name="queue"/> or <paramref name="redelivery"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentOutOfRangeException">
    /// <paramref name="delay"/> is negative or greater than <see cref="InMemoryTransportOptions.MaxDeferDelay"/>.
    /// Thrown by the argument guards before anything is accepted, so the caller still owns the slot, the
    /// buffer and its permit.
    /// </exception>
    /// <remarks>
    /// <b>Permit precondition.</b> On a bounded instance the caller holds a permit acquired through
    /// <see cref="WaitForPendingCapacityAsync"/>; a <see langword="true"/> result hands it to the entry. With
    /// a <see langword="false"/> result, or an argument-guard exception, the caller still holds it and gives
    /// it back with <see cref="ReleasePendingCapacity"/>.
    /// <para>
    /// <b>Exception contract.</b> The argument guards run first and take nothing. Any other exception —
    /// from creating the timer or from <see cref="ITimer.Change"/>, including an
    /// <see cref="ArgumentOutOfRangeException"/> raised by it — means the entry was accepted and rolled back:
    /// the timer is disposed, the slot is released, the buffer is returned, the permit is retired, an
    /// <c>Error</c> is logged (metric reason <c>internal_error</c>) and the exception is rethrown. The caller
    /// then releases nothing.
    /// </para>
    /// </remarks>
    internal bool TrySchedule(InMemoryQueue queue, InMemoryDelivery redelivery, TimeSpan delay)
    {
        ArgumentNullException.ThrowIfNull(queue);
        ArgumentNullException.ThrowIfNull(redelivery);
        ArgumentOutOfRangeException.ThrowIfLessThan(delay, TimeSpan.Zero);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(delay, InMemoryTransportOptions.MaxDeferDelay);

        // Nothing has been created yet: the caller still owns the slot and the buffer and must clean up.
        if (Volatile.Read(ref _disposed) != 0)
        {
            return false;
        }

        long id = Interlocked.Increment(ref _nextId);
        var pending = new Pending(queue, redelivery);
        bool published = false;

        try
        {
            // Infinite due time first — see this type's remarks on timer ordering. The timer is created with
            // the execution context NOT captured (a timer would otherwise keep the creating flow alive for
            // its whole life); SuppressFlow throws when flow is already suppressed on this thread, hence the
            // guard — the same one InMemoryMessageScheduler uses.
            pending.Timer = ExecutionContext.IsFlowSuppressed()
                ? _timeProvider.CreateTimer(TimerCallback, id, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan)
                : CreateTimerWithSuppressedFlow(id);
            _pending[id] = pending;
            published = true;

            if (Volatile.Read(ref _disposed) != 0)
            {
                if (_pending.TryRemove(id, out _))
                {
                    // We won the race: Dispose()'s own sweep either already finished or never started looking
                    // for this id — nobody else will ever clean this entry up, so we must, right here.
                    try
                    {
                        pending.Timer.Dispose();
                        ReleaseAndReturn(pending);
                    }
                    finally
                    {
                        RetirePermit();
                    }

                    _diagnostics.DeliveriesDroppedOnShutdown(pending.Queue.Name, 1);
                }

                // Otherwise Dispose()'s sweep already claimed and fully cleaned up this entry. Either way,
                // ownership was successfully transferred away from the caller.
                return true;
            }

            pending.Timer.Change(delay, Timeout.InfiniteTimeSpan);
            return true;
        }
        catch (Exception exception)
        {
            // Anything thrown from here on — creating the timer, publishing the entry or arming it, even an
            // ArgumentOutOfRangeException from Timer.Change — means the entry was accepted and is rolled
            // back; it is never an argument guard (those ran before this point).
            RollBackFailedArming(id, pending, published, exception);
            throw;
        }
    }

    private ITimer CreateTimerWithSuppressedFlow(long id)
    {
        using (ExecutionContext.SuppressFlow())
        {
            return _timeProvider.CreateTimer(TimerCallback, id, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        }
    }

    /// <summary>
    /// Retires an entry whose creation or arming failed: when it was already published, only the winner of
    /// the pending-map removal cleans up (otherwise <see cref="Dispose"/>'s sweep already did); an entry
    /// that was never published is always cleaned up here. Reports the failure; never throws, so the
    /// original exception is the one that propagates.
    /// </summary>
    private void RollBackFailedArming(long id, Pending pending, bool published, Exception exception)
    {
        if (!published || _pending.TryRemove(id, out _))
        {
            try
            {
                try
                {
                    pending.Timer?.Dispose();
                }
                catch (Exception)
                {
                    // Disposing a half-created timer must not mask the arming failure being reported below.
                }

                ReleaseAndReturn(pending);
            }
            finally
            {
                RetirePermit();
            }
        }

        _diagnostics.DelayedRedeliveryFailed(pending.Queue.Name, DelayedRedeliveryFailure.ArmingFailed, exception);
    }

    private void TimerCallback(object? state)
    {
        long id = (long)state!;
        if (!_pending.TryRemove(id, out Pending? pending))
        {
            // Already claimed by Dispose()'s sweep.
            return;
        }

        // rollBack stays true until the channel owns the element. writeStarted marks the moment the entry
        // may already belong to the channel: an exception from TryWriteReserved can come from dropping a
        // late write after the channel accepted it, so it must not roll the entry back a second time.
        bool rollBack = true;
        bool writeStarted = false;
        bool droppedOnShutdown = false;
        try
        {
            pending.Timer!.Dispose();

            if (Volatile.Read(ref _disposed) != 0)
            {
                droppedOnShutdown = true;
            }
            else
            {
                writeStarted = true;
                if (pending.Queue.TryWriteReserved(pending.Redelivery))
                {
                    rollBack = false;
                }
                else
                {
                    _diagnostics.DeferredRedeliveryFailed(
                        pending.Queue.Name,
                        new InvalidOperationException(
                            $"Queue '{pending.Queue.Name}' failed to write a reserved delivery: the channel is at capacity."));
                }
            }
        }
        catch (Exception exception)
        {
            // Nothing may escape onto the timer thread: report it. After the write started the channel owns
            // the element, so no rollback.
            if (writeStarted)
            {
                rollBack = false;
            }

            _diagnostics.DelayedRedeliveryFailed(pending.Queue.Name, DelayedRedeliveryFailure.CallbackFailed, exception);
        }
        finally
        {
            try
            {
                if (rollBack)
                {
                    ReleaseAndReturn(pending);
                }

                if (droppedOnShutdown)
                {
                    _diagnostics.DeliveriesDroppedOnShutdown(pending.Queue.Name, 1);
                }
            }
            catch (Exception exception)
            {
                _diagnostics.DelayedRedeliveryFailed(pending.Queue.Name, DelayedRedeliveryFailure.CallbackFailed, exception);
            }
            finally
            {
                RetirePermit();
            }
        }
    }

    /// <summary>
    /// Claims every entry still pending, disposes its timer, releases its queue slot, returns its buffer,
    /// retires its permit, and reports one aggregated <c>DeliveriesDroppedOnShutdown</c> count per queue.
    /// Idempotent.
    /// </summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        if (_pending.IsEmpty)
        {
            return;
        }

        var droppedPerQueue = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (KeyValuePair<long, Pending> entry in _pending)
        {
            if (!_pending.TryRemove(entry.Key, out Pending? pending))
            {
                // Already claimed by the timer callback, or by a concurrent TrySchedule's own recheck.
                continue;
            }

            try
            {
                pending.Timer!.Dispose();
                ReleaseAndReturn(pending);
            }
            finally
            {
                RetirePermit();
            }

            droppedPerQueue[pending.Queue.Name] = droppedPerQueue.GetValueOrDefault(pending.Queue.Name) + 1;
        }

        foreach (KeyValuePair<string, int> dropped in droppedPerQueue)
        {
            _diagnostics.DeliveriesDroppedOnShutdown(dropped.Key, dropped.Value);
        }
    }

    private void ReleaseAndReturn(Pending pending)
    {
        pending.Queue.ReleaseSlot();
        _pool.Return(pending.Redelivery.Buffer);
    }

    /// <summary>
    /// Gives one permit back. The only place a permit is released; called explicitly wherever an accepted
    /// entry is retired. Catches only <see cref="SemaphoreFullException"/> — a caller broke the permit
    /// precondition — and counts it instead of throwing, so it never replaces an arming exception or aborts
    /// <see cref="Dispose"/>'s sweep. A no-op when unbounded.
    /// </summary>
    private void RetirePermit()
    {
        if (_permits is null)
        {
            return;
        }

        try
        {
            _permits.Release();
        }
        catch (SemaphoreFullException)
        {
            Interlocked.Increment(ref _permitInvariantViolations);
        }
    }

    private sealed class Pending(InMemoryQueue queue, InMemoryDelivery redelivery)
    {
        internal InMemoryQueue Queue { get; } = queue;

        internal InMemoryDelivery Redelivery { get; } = redelivery;

        internal ITimer? Timer { get; set; }
    }
}
