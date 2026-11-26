using System.ComponentModel;

namespace BareWire.Abstractions.Transport;

/// <summary>
/// Implemented by transport adapters that can redeliver a failed message to its own endpoint after a delay,
/// as the building block of delayed redelivery (second-level retry).
/// </summary>
/// <remarks>
/// This is an advanced extension point for transport authors; application code does not call it.
/// </remarks>
[EditorBrowsable(EditorBrowsableState.Advanced)]
public interface IDelayedRedeliveryTransport
{
    /// <summary>
    /// Gets the longest delay this transport can apply to a single redelivery. Delays above this value
    /// are not accepted by <see cref="RedeliverAsync"/>.
    /// </summary>
    TimeSpan MaxDelay { get; }

    /// <summary>
    /// Republishes <paramref name="message"/> to its originating endpoint so that it is delivered again
    /// after <paramref name="delay"/>, tagged with the given redelivery <paramref name="level"/>.
    /// </summary>
    /// <remarks>
    /// The message is only borrowed. The implementation must not dispose it, and must not use its
    /// <see cref="InboundMessage.Body"/>, <see cref="InboundMessage.Headers"/> or pooled buffer after the
    /// returned <see cref="ValueTask"/> completes — also when it completes because of a timeout,
    /// cancellation or failure. The caller stays the owner of the message and releases it after settlement.
    /// </remarks>
    /// <param name="message">The failed message to redeliver. Borrowed; see remarks.</param>
    /// <param name="level">The one-based delayed redelivery level this redelivery belongs to.</param>
    /// <param name="delay">How long to wait before the message is delivered again. Must not exceed <see cref="MaxDelay"/>.</param>
    /// <param name="cancellationToken">A token that cancels the operation.</param>
    /// <returns>A task that completes when the transport has durably accepted the redelivery.</returns>
    ValueTask RedeliverAsync(
        InboundMessage message,
        int level,
        TimeSpan delay,
        CancellationToken cancellationToken = default);
}
