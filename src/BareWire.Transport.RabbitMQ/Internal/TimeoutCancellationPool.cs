using System.Collections.Concurrent;

namespace BareWire.Transport.RabbitMQ.Internal;

/// <summary>
/// A bounded pool of <see cref="CancellationTokenSource"/> instances used for per-call confirm timeouts, so the
/// delayed redelivery path does not allocate a source for every message.
/// </summary>
/// <remarks>
/// Reuse works only for sources created on <see cref="TimeProvider.System"/>: a source created from any other
/// <see cref="TimeProvider"/> (for example a fake clock in tests) never passes
/// <see cref="CancellationTokenSource.TryReset"/> and is disposed on <see cref="Return"/> instead of pooled.
/// A source that has been cancelled is never reused. The pool holds at most <see cref="MaxPooled"/> idle sources.
/// </remarks>
internal sealed class TimeoutCancellationPool : IDisposable
{
    /// <summary>The largest number of idle sources the pool keeps.</summary>
    internal const int MaxPooled = 64;

    private readonly TimeProvider _timeProvider;
    private readonly ConcurrentQueue<CancellationTokenSource> _pool = new();
    private int _count;
    private int _disposed;

    internal TimeoutCancellationPool(TimeProvider timeProvider)
    {
        ArgumentNullException.ThrowIfNull(timeProvider);
        _timeProvider = timeProvider;
    }

    /// <summary>The number of idle sources currently pooled.</summary>
    internal int PooledCount => Volatile.Read(ref _count);

    /// <summary>Rents a source that cancels itself after <paramref name="timeout"/>.</summary>
    /// <param name="timeout">The timeout; must be positive.</param>
    internal CancellationTokenSource Rent(TimeSpan timeout)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(timeout, TimeSpan.Zero);

        if (_pool.TryDequeue(out CancellationTokenSource? pooled))
        {
            Interlocked.Decrement(ref _count);
            pooled.CancelAfter(timeout);
            return pooled;
        }

        var created = new CancellationTokenSource(Timeout.InfiniteTimeSpan, _timeProvider);
        created.CancelAfter(timeout);
        return created;
    }

    /// <summary>
    /// Returns a source: it is pooled when it can be reset and a slot is free, otherwise disposed. The caller must
    /// have disposed every registration on its token before returning it.
    /// </summary>
    internal void Return(CancellationTokenSource source)
    {
        ArgumentNullException.ThrowIfNull(source);

        if (Volatile.Read(ref _disposed) != 0 || !source.TryReset())
        {
            source.Dispose();
            return;
        }

        if (Interlocked.Increment(ref _count) > MaxPooled)
        {
            Interlocked.Decrement(ref _count);
            source.Dispose();
            return;
        }

        _pool.Enqueue(source);

        // Dispose() may have drained the queue between the flag check and the enqueue.
        if (Volatile.Read(ref _disposed) != 0)
        {
            Drain();
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        Interlocked.Exchange(ref _disposed, 1);
        Drain();
    }

    private void Drain()
    {
        while (_pool.TryDequeue(out CancellationTokenSource? pooled))
        {
            Interlocked.Decrement(ref _count);
            pooled.Dispose();
        }
    }
}
