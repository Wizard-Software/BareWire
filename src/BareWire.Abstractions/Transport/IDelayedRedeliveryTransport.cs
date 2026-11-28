using System.ComponentModel;
using BareWire.Abstractions.Exceptions;

namespace BareWire.Abstractions.Transport;

/// <summary>
/// Implemented by transport adapters that can redeliver a failed message to its own endpoint after a delay,
/// as the building block of delayed redelivery (second-level retry).
/// </summary>
/// <remarks>
/// <para>
/// This is an advanced extension point for transport authors; application code does not call it.
/// </para>
/// <para>
/// A transport never delivers a message carrying a <c>BW-Redelivered</c> or <c>BW-RedeliveryCount</c> header that
/// came from the wire: it sets these headers itself and only for copies it redelivered, because the core trusts
/// them as transport signals.
/// </para>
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
    /// <para>
    /// The message is only borrowed. The implementation must not dispose it, and must not use its
    /// <see cref="InboundMessage.Body"/>, <see cref="InboundMessage.Headers"/> or pooled buffer after the
    /// returned <see cref="ValueTask"/> completes — also when it completes because of a timeout,
    /// cancellation or failure. The caller stays the owner of the message and releases it after settlement.
    /// </para>
    /// <para>
    /// Outcome contract: completing normally means the transport has taken over responsibility for the copy; a
    /// broker transport completes normally only after a publisher confirm. Throwing
    /// <see cref="DelayedRedeliveryRejectedException"/> means the broker unambiguously rejected the copy (a negative
    /// confirm, a returned unroutable message) and the copy does not exist. Any other exception (timeout, closed
    /// channel, connection failure) is an ambiguous outcome: the copy may or may not exist, and the caller
    /// treats it as such. Cancellation through <paramref name="cancellationToken"/> surfaces as
    /// <see cref="OperationCanceledException"/>.
    /// </para>
    /// </remarks>
    /// <param name="message">The failed message to redeliver. Borrowed; see remarks.</param>
    /// <param name="level">The one-based delayed redelivery level this redelivery belongs to.</param>
    /// <param name="delay">How long to wait before the message is delivered again. Must not exceed <see cref="MaxDelay"/>.</param>
    /// <param name="cancellationToken">A token that cancels the operation.</param>
    /// <returns>
    /// A task that completes when the transport has accepted the redelivery. The in-memory transport also
    /// completes normally without creating a copy when the original message is already settled or swept, when its
    /// body has been released, or when the adapter is closed; a broker transport completes normally only after a
    /// publisher confirm.
    /// </returns>
    /// <exception cref="DelayedRedeliveryRejectedException">
    /// The broker unambiguously rejected the copy; the copy does not exist.
    /// </exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled.</exception>
    ValueTask RedeliverAsync(
        InboundMessage message,
        int level,
        TimeSpan delay,
        CancellationToken cancellationToken = default);
}
