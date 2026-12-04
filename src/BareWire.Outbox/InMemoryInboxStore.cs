using System.Collections.Concurrent;

namespace BareWire.Outbox;

internal sealed class InMemoryInboxStore : IInboxStore
{
    private readonly record struct LockKey(Guid MessageId, string ConsumerType);

    private readonly record struct LockState(DateTimeOffset ExpiresAt, bool Processed);

    private readonly ConcurrentDictionary<LockKey, LockState> _locks = new();

    public ValueTask<InboxLockResult> TryLockAsync(
        Guid messageId,
        string consumerType,
        TimeSpan lockTimeout,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(consumerType);
        cancellationToken.ThrowIfCancellationRequested();

        var key = new LockKey(messageId, consumerType);

        // One clock read: the same instant defines both the expiry boundary and the new expiry.
        DateTimeOffset now = DateTimeOffset.UtcNow;
        DateTimeOffset expiry = now + lockTimeout;

        // Compare-and-swap loop: every failed TryUpdate means another thread changed the entry,
        // so the loop makes progress and re-classifies against the new state.
        for (;;)
        {
            if (_locks.TryAdd(key, new LockState(expiry, Processed: false)))
            {
                return ValueTask.FromResult(InboxLockResult.Acquired);
            }

            if (!_locks.TryGetValue(key, out LockState existingState))
            {
                continue; // Removed concurrently (cleanup) — retry the insert.
            }

            if (existingState.Processed)
            {
                return ValueTask.FromResult(InboxLockResult.Processed);
            }

            if (existingState.ExpiresAt > now)
            {
                return ValueTask.FromResult(InboxLockResult.ActiveClaim);
            }

            // Expired and unprocessed: replace with a fresh claim; TryUpdate guards against a racing refresh.
            if (_locks.TryUpdate(key, new LockState(expiry, Processed: false), existingState))
            {
                return ValueTask.FromResult(InboxLockResult.Acquired);
            }
        }
    }

    public ValueTask MarkProcessedAsync(
        Guid messageId,
        string consumerType,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(consumerType);
        cancellationToken.ThrowIfCancellationRequested();

        var key = new LockKey(messageId, consumerType);
        _locks.AddOrUpdate(
            key,
            _ => new LockState(DateTimeOffset.UtcNow, Processed: true),
            (_, existing) => existing with { Processed = true });
        return ValueTask.CompletedTask;
    }

    public ValueTask CleanupAsync(
        TimeSpan retention,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        // Remove entries whose lock was last set more than (retention) ago.
        // Since the expiry stored is (lock acquired time + lockTimeout), entries
        // that expired more than (retention - lockTimeout) ago are eligible.
        // For simplicity: remove all entries whose expiry is older than (now - retention).
        DateTimeOffset cutoff = DateTimeOffset.UtcNow - retention;

        foreach ((LockKey key, LockState state) in _locks)
        {
            if (!state.Processed && state.ExpiresAt <= cutoff)
            {
                _locks.TryRemove(key, out _);
            }
        }

        return ValueTask.CompletedTask;
    }
}
