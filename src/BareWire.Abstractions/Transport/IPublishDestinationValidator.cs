using BareWire.Abstractions.Exceptions;

namespace BareWire.Abstractions.Transport;

/// <summary>
/// Lets a transport adapter reject a typed publish that has no destination while the caller still waits for
/// <c>PublishAsync</c>. The send itself runs later on the publisher loop, where the caller can no longer be told.
/// </summary>
/// <remarks>
/// This is an internal coordination protocol between the bus and transport adapters, in the same way
/// as <see cref="ITransportStartHook"/>. It is not part of the public <see cref="ITransportAdapter"/> surface.
/// </remarks>
internal interface IPublishDestinationValidator
{
    /// <summary>
    /// Checks that the transport can send a message that carries no <c>BW-Exchange</c> header.
    /// </summary>
    /// <param name="messageType">The published message type, named in the exception.</param>
    /// <exception cref="BareWireConfigurationException">The transport has no default destination.</exception>
    void ThrowIfNoDefaultDestination(Type messageType);
}
