namespace BareWire.Pipeline;

/// <summary>
/// Keys for <see cref="BareWire.Abstractions.Pipeline.MessageContext.Items"/> used only inside BareWire.
/// They are intentionally not part of the public well-known keys.
/// </summary>
internal static class InternalItemKeys
{
    /// <summary>
    /// Set on the failure path only, after a consumer-level retry policy has been exhausted, so that the
    /// endpoint-level retry does not re-run the consumer.
    /// </summary>
    internal const string ConsumerRetryExhausted = "retry:consumer-exhausted";

    /// <summary>
    /// Failure path only: a deserialization exception captured inside the consumer retry pipeline and
    /// rethrown after it, outside the exhausted-marker handling.
    /// </summary>
    internal const string ConsumerRetryCapturedException = "retry:consumer-captured-exception";

    /// <summary>
    /// Set before the pipeline runs on an endpoint with an active delayed-redelivery stage, when the delivery
    /// is a redelivered copy that must run a single in-process attempt (the full in-process retry sequence runs
    /// on the first delivery only, unless the policy asks for it on every cycle). Read by the runner only.
    /// </summary>
    internal const string DelayedRedeliverySingleAttempt = "redelivery:single-attempt";
}
