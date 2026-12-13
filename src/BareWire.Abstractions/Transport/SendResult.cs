namespace BareWire.Abstractions.Transport;

/// <summary>
/// Represents the result of a transport-level send operation, capturing whether
/// the broker confirmed receipt and the associated delivery tag.
/// </summary>
/// <param name="IsConfirmed">
/// Indicates whether the broker confirmed durable receipt of the message (publisher confirms).
/// <c>true</c> when a positive acknowledgement was received; <c>false</c> when unconfirmed or negatively acknowledged.
/// </param>
/// <param name="DeliveryTag">
/// The transport-specific delivery tag assigned to this send operation.
/// Zero when the transport does not support publisher confirms.
/// </param>
public readonly record struct SendResult(bool IsConfirmed, ulong DeliveryTag)
{
    // Set by a transport on an unconfirmed message that may succeed when it is sent again, for example after a broker
    // nack. A permanent rejection (no exchange, no route) must leave it false: the publisher loop of the bus waits
    // between the attempts, so a pointless retry delays every other publish.
    internal bool IsRetryable { get; init; }
}
