namespace BareWire.Abstractions.Transport;

/// <summary>
/// Lets the publisher loop of the bus retry a refused message without letting later messages overtake it.
/// </summary>
/// <remarks>
/// This is an internal coordination protocol between the bus and transport adapters, in the same way
/// as <see cref="ITransportStartHook"/>. It is not part of the public <see cref="ITransportAdapter"/> surface.
/// Only an adapter that learns the outcome of one message before it sends the next one can implement it.
/// </remarks>
internal interface IOrderedRetryTransport
{
    /// <summary>
    /// Sends a batch like <see cref="ITransportAdapter.SendBatchAsync"/>, but stops at the first message with a
    /// retryable refusal.
    /// </summary>
    /// <param name="messages">The messages to send, in order.</param>
    /// <param name="cancellationToken">A token to cancel the send.</param>
    /// <returns>
    /// One result per message. The refused message and all messages after it, which were not sent, are not confirmed
    /// and have <see cref="SendResult.IsRetryable"/> set.
    /// </returns>
    Task<IReadOnlyList<SendResult>> SendBatchUntilRefusedAsync(
        IReadOnlyList<OutboundMessage> messages,
        CancellationToken cancellationToken = default);
}
