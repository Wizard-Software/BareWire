namespace BareWire.Abstractions.Exceptions;

/// <summary>
/// Thrown when a message's inbox claim is still held by an earlier, unfinished delivery, so the message
/// can neither be processed nor acknowledged as a duplicate.
/// </summary>
/// <remarks>
/// The message is redelivered to the next due level instead of being acknowledged as a duplicate.
/// </remarks>
public sealed class InboxClaimActiveException : BareWireException
{
    /// <summary>
    /// Gets the inbox key of the message: its framework message identifier, never a raw wire header value.
    /// </summary>
    public string MessageId { get; }

    /// <summary>
    /// Gets the configured name of the endpoint on which the claim is held.
    /// </summary>
    public string EndpointName { get; }

    /// <summary>
    /// Initializes a new instance of <see cref="InboxClaimActiveException"/>.
    /// </summary>
    /// <param name="messageId">
    /// The parsed inbox key of the message (its framework message identifier), never a raw wire header value.
    /// Must not be null.
    /// </param>
    /// <param name="endpointName">The configured endpoint name. Must not be null.</param>
    public InboxClaimActiveException(string messageId, string endpointName)
        : base(BuildMessage(messageId, endpointName))
    {
        MessageId = messageId;
        EndpointName = endpointName;
    }

    private static string BuildMessage(string messageId, string endpointName)
    {
        ArgumentNullException.ThrowIfNull(messageId);
        ArgumentNullException.ThrowIfNull(endpointName);

        return $"Inbox claim for message '{messageId}' on endpoint '{endpointName}' is still active; " +
               "the message is redelivered to the next due level instead of being acknowledged as a duplicate.";
    }
}
