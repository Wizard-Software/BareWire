namespace BareWire.Abstractions.Transport;

/// <summary>
/// Names of the reserved headers used by delayed redelivery.
/// </summary>
/// <remarks>
/// These headers are reserved for the framework: they are written only by the transport when it republishes
/// a message for delayed redelivery. A value read from the wire is untrusted input and is clamped when read.
/// </remarks>
public static class DelayedRedeliveryHeaders
{
    /// <summary>
    /// Header carrying the number of delayed redeliveries the message has already been through.
    /// </summary>
    public const string Count = "BW-DelayedRedeliveryCount";

    /// <summary>
    /// Header carrying the number of times the message was deferred, instead of redelivered, because it
    /// could not be processed yet.
    /// </summary>
    public const string Deferrals = "BW-DelayedRedeliveryDeferrals";
}
