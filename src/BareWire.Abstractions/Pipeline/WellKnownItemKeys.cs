namespace BareWire.Abstractions.Pipeline;

/// <summary>
/// Well-known keys for <see cref="MessageContext.Items"/>.
/// </summary>
public static class WellKnownItemKeys
{
    /// <summary>Inbox deduplication filter skipped this message as a duplicate.</summary>
    public const string InboxFiltered = "inbox:filtered";

    /// <summary>
    /// The value stored under this key in <see cref="MessageContext.Items"/> is an <see cref="Action"/>
    /// that the retry middleware invokes before every retry attempt (never before the first attempt).
    /// It lets outer middleware, such as the transactional or in-memory outbox, discard side effects buffered
    /// by the failed attempt so they are not duplicated by the next one.
    /// This is a single slot owned by the outbox middleware (transactional or in-memory) when one is present:
    /// other middleware must not overwrite or remove it, and callbacks stored here must not throw.
    /// </summary>
    public const string RetryAttemptStarting = "retry:attempt-starting";

    /// <summary>
    /// Marks the message as running on an endpoint with an active delayed-redelivery stage. Framework-only:
    /// written only by the core delayed-redelivery runner, never by user code or from wire headers.
    /// </summary>
    public const string DelayedRedeliveryActive = "redelivery:delayed-active";

    /// <summary>
    /// Whether the transport has delivered this message before. Framework-only: written by the core receive
    /// endpoint runner from the transport's own redelivery signal (for example the broker's redelivered flag
    /// stamped as a header, or an in-memory delivery counter header) and never from wire headers. It is written
    /// only on endpoints with an active delayed-redelivery stage, together with <see cref="DelayedRedeliveryActive"/>; on other endpoints
    /// the key is absent.
    /// </summary>
    public const string Redelivered = "transport:redelivered";
}
