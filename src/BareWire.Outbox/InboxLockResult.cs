namespace BareWire.Outbox;

/// <summary>
/// Outcome of an <see cref="IInboxStore.TryLockAsync"/> attempt.
/// </summary>
/// <remarks>
/// Values start at 1 on purpose: <c>default(InboxLockResult)</c> (0) is not a valid outcome.
/// Only <see cref="Acquired"/> permits processing; every other value — including <c>0</c> and any
/// undefined value — means the lock was not obtained (fail closed).
/// </remarks>
internal enum InboxLockResult
{
    /// <summary>The lock was acquired (fresh insert, or re-lock of an unprocessed entry whose <c>ExpiresAt &lt;= now</c>).</summary>
    Acquired = 1,

    /// <summary>The entry carries the processed marker; this takes precedence over any claim.</summary>
    Processed = 2,

    /// <summary>An unprocessed entry holds an active claim (<c>ExpiresAt &gt; now</c>), or a re-lock race was lost.</summary>
    ActiveClaim = 3,
}
