namespace BareWire.Outbox;

internal interface IInboxStore
{
    /// <summary>
    /// Tries to lock the inbox entry for <paramref name="messageId"/> and <paramref name="consumerType"/>.
    /// </summary>
    /// <returns>
    /// <see cref="InboxLockResult.Acquired"/> for a fresh insert or a re-lock of an unprocessed entry whose
    /// <c>ExpiresAt &lt;= now</c>; <see cref="InboxLockResult.Processed"/> when the entry carries the processed
    /// marker (takes precedence over any claim); <see cref="InboxLockResult.ActiveClaim"/> for an unprocessed
    /// entry with <c>ExpiresAt &gt; now</c> or a lost re-lock race. Only <see cref="InboxLockResult.Acquired"/>
    /// permits processing — any other value, including <c>default</c> (0), means no lock was obtained.
    /// </returns>
    ValueTask<InboxLockResult> TryLockAsync(
        Guid messageId,
        string consumerType,
        TimeSpan lockTimeout,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Marks an inbox entry as permanently processed, preventing future re-lock attempts
    /// even after the lock expires.
    /// </summary>
    ValueTask MarkProcessedAsync(
        Guid messageId,
        string consumerType,
        CancellationToken cancellationToken = default);

    ValueTask CleanupAsync(
        TimeSpan retention,
        CancellationToken cancellationToken = default);
}
