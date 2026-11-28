using System.Collections.Concurrent;
using RabbitMQ.Client;

namespace BareWire.Transport.RabbitMQ.Internal;

/// <summary>
/// The long-lived publisher-confirm channels of delayed redelivery, one per endpoint queue.
/// </summary>
/// <remarks>
/// <para>
/// The hot path takes no lock: an entry publishes a <see cref="ChannelLease"/> in a field read with
/// <see cref="Volatile"/>, and an open lease is returned synchronously. Only creating or replacing a channel takes the
/// semaphore of the entry, and that wait and the channel factory are bounded by the token the caller passes (the
/// confirm timeout), so a hung creation never holds a caller for longer than the timeout.
/// </para>
/// <para>
/// Detaching a channel is a <see cref="Interlocked.CompareExchange{T}(ref T, T, T)"/> on the entry field and never waits:
/// the owner of the detach hands the channel to <c>closeDetachedChannel</c>, which closes it outside any lock. A lease
/// that was already replaced detaches nothing.
/// </para>
/// </remarks>
internal sealed class DelayedRedeliveryChannelSet : IAsyncDisposable
{
    private readonly ConcurrentDictionary<string, Entry> _entries = new(StringComparer.Ordinal);
    private readonly Func<CancellationToken, Task<IChannel>> _createChannel;
    private readonly Func<IChannel, Task> _closeDetachedChannel;
    private readonly int _timeoutsBeforeReplace;
    private int _disposed;

    /// <summary>Initializes the set.</summary>
    /// <param name="createChannel">Creates a confirm channel; must honour the token it receives.</param>
    /// <param name="closeDetachedChannel">
    /// Starts closing a channel that was detached from its entry, and returns the (tracked) close. It must not throw
    /// and is never awaited here, so closing never blocks a caller.
    /// </param>
    /// <param name="timeoutsBeforeReplace">The number of consecutive confirm timeouts that replaces a channel.</param>
    internal DelayedRedeliveryChannelSet(
        Func<CancellationToken, Task<IChannel>> createChannel,
        Func<IChannel, Task> closeDetachedChannel,
        int timeoutsBeforeReplace)
    {
        ArgumentNullException.ThrowIfNull(createChannel);
        ArgumentNullException.ThrowIfNull(closeDetachedChannel);
        ArgumentOutOfRangeException.ThrowIfLessThan(timeoutsBeforeReplace, 1);

        _createChannel = createChannel;
        _closeDetachedChannel = closeDetachedChannel;
        _timeoutsBeforeReplace = timeoutsBeforeReplace;
    }

    /// <summary>Gets the open channel of an endpoint queue, creating it when there is none.</summary>
    /// <param name="endpointQueue">The endpoint queue name.</param>
    /// <param name="cancellationToken">
    /// The confirm-timeout token; it bounds both the entry semaphore wait and the channel factory.
    /// </param>
    /// <exception cref="ObjectDisposedException">The set was disposed.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> fired.</exception>
    internal ValueTask<ChannelLease> GetOrCreateAsync(string endpointQueue, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(endpointQueue);
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

        Entry entry = _entries.GetOrAdd(endpointQueue, static _ => new Entry());

        // Fast path: no semaphore, no allocation.
        if (Volatile.Read(ref entry.Current) is { Channel.IsOpen: true } current)
        {
            return new ValueTask<ChannelLease>(current);
        }

        return new ValueTask<ChannelLease>(GetOrCreateSlowAsync(entry, cancellationToken));
    }

    /// <summary>Records an unambiguous broker answer (confirm, nack, return): the timeout streak ends.</summary>
    /// <param name="lease">The lease the answer arrived on.</param>
#pragma warning disable CA1822 // An instance member on purpose: the set owns the lease protocol, like RecordTimeout.
    internal void RecordBrokerResponse(ChannelLease lease)
#pragma warning restore CA1822
    {
        ArgumentNullException.ThrowIfNull(lease);
        Interlocked.Exchange(ref lease.Timeouts, 0);
    }

    /// <summary>Records a confirm timeout; the channel is detached on the configured consecutive timeout.</summary>
    /// <param name="lease">The lease the timeout was observed on.</param>
    /// <returns><see langword="true"/> when this call detached the channel.</returns>
    internal bool RecordTimeout(ChannelLease lease)
    {
        ArgumentNullException.ThrowIfNull(lease);

        return Interlocked.Increment(ref lease.Timeouts) >= _timeoutsBeforeReplace && Detach(lease);
    }

    /// <summary>Detaches the channel of a lease whose outcome is unknown; a replaced lease detaches nothing.</summary>
    /// <param name="lease">The lease to invalidate.</param>
    internal void Invalidate(ChannelLease lease)
    {
        ArgumentNullException.ThrowIfNull(lease);
        _ = Detach(lease);
    }

    /// <summary>
    /// Detaches every channel and starts closing it; does not wait for the closes (the owner of
    /// <c>closeDetachedChannel</c> tracks them).
    /// </summary>
    public ValueTask DisposeAsync()
    {
        // The flag is set before the sweep. Pairs with the re-check in the slow path after a lease is published:
        // either this sweep sees the lease, or the creator sees the flag, so a channel is never left behind.
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return ValueTask.CompletedTask;
        }

        foreach (Entry entry in _entries.Values)
        {
            if (Interlocked.Exchange(ref entry.Current, null) is { } lease)
            {
                StartClose(lease.Channel);
            }
        }

        // The entry semaphores are intentionally not disposed: they never expose a wait handle, and disposing one
        // under a waiter would turn its wait into an ObjectDisposedException instead of the token it observes.
        return ValueTask.CompletedTask;
    }

    private bool Detach(ChannelLease lease)
    {
        if (!ReferenceEquals(Interlocked.CompareExchange(ref lease.Owner.Current, null, lease), lease))
        {
            return false;
        }

        StartClose(lease.Channel);
        return true;
    }

    private async Task<ChannelLease> GetOrCreateSlowAsync(Entry entry, CancellationToken cancellationToken)
    {
        await entry.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);

        IChannel? detached = null;
        try
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

            // Another caller may have created the channel while this one waited.
            ChannelLease? existing = Volatile.Read(ref entry.Current);
            if (existing is { Channel.IsOpen: true })
            {
                return existing;
            }

            // A lease whose channel closed is detached here and closed after the semaphore is released.
            if (existing is not null && ReferenceEquals(Interlocked.CompareExchange(ref entry.Current, null, existing), existing))
            {
                detached = existing.Channel;
            }

            Task<IChannel> creation = _createChannel(cancellationToken);
            IChannel channel;
            try
            {
                // A factory that ignores the token must not hold the caller past it.
                channel = await creation.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Also covers a creation that completed at the same moment: the late handler sees its final state.
                CloseWhenLate(creation);
                throw;
            }

            var lease = new ChannelLease(channel, entry);

            // Publish, then re-check (see DisposeAsync).
            Interlocked.Exchange(ref entry.Current, lease);
            if (Volatile.Read(ref _disposed) != 0)
            {
                if (ReferenceEquals(Interlocked.CompareExchange(ref entry.Current, null, lease), lease))
                {
                    StartClose(channel);
                }

                throw new ObjectDisposedException(GetType().FullName);
            }

            return lease;
        }
        finally
        {
            entry.Gate.Release();

            if (detached is not null)
            {
                StartClose(detached);
            }
        }
    }

    // The creation was abandoned: a channel it delivers later is closed, a failure is observed and dropped.
    private void CloseWhenLate(Task<IChannel> creation) =>
        _ = creation.ContinueWith(
            static (task, state) =>
            {
                var set = (DelayedRedeliveryChannelSet)state!;
                if (task.IsCompletedSuccessfully)
                {
                    set.StartClose(task.Result);
                }
                else
                {
                    _ = task.Exception;
                }
            },
            this,
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);

    private void StartClose(IChannel channel)
    {
        try
        {
            _ = _closeDetachedChannel(channel);
        }
        catch (Exception)
        {
            // The delegate never throws; this backstop keeps one failing close from skipping the others.
        }
    }

    /// <summary>The state of one endpoint queue: its creation gate and the published lease.</summary>
    // The gate is intentionally never disposed (see DisposeAsync), so the entry is not IDisposable.
#pragma warning disable CA1001
    internal sealed class Entry
    {
        internal readonly SemaphoreSlim Gate = new(1, 1);

        // Read with Volatile, written with Interlocked only.
        internal ChannelLease? Current;
    }
#pragma warning restore CA1001
}

/// <summary>A channel of a <see cref="DelayedRedeliveryChannelSet"/> together with its consecutive timeout count.</summary>
internal sealed class ChannelLease
{
    // Changed only through Interlocked.
    internal int Timeouts;

    internal ChannelLease(IChannel channel, DelayedRedeliveryChannelSet.Entry owner)
    {
        ArgumentNullException.ThrowIfNull(channel);
        ArgumentNullException.ThrowIfNull(owner);

        Channel = channel;
        Owner = owner;
    }

    /// <summary>Gets the confirm channel.</summary>
    internal IChannel Channel { get; }

    /// <summary>Gets the entry that published this lease.</summary>
    internal DelayedRedeliveryChannelSet.Entry Owner { get; }
}
