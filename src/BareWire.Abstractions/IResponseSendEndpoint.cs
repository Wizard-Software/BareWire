using BareWire.Abstractions.Serialization;

namespace BareWire.Abstractions;

/// <summary>
/// Internal capability of the bus send endpoint: sends a response produced by
/// <see cref="ConsumeContext.RespondAsync{T}"/> so the publish metrics use a fixed, bounded endpoint value
/// instead of the per-request reply queue name. Kept internal so no public <see cref="ISendEndpoint"/> member is added.
/// </summary>
internal interface IResponseSendEndpoint
{
    /// <summary>Sends a typed response through the endpoint.</summary>
    /// <typeparam name="T">The response message type.</typeparam>
    /// <param name="response">The response message.</param>
    /// <param name="cancellationToken">A token to cancel the send operation.</param>
    Task SendResponseAsync<T>(T response, CancellationToken cancellationToken = default) where T : class;

    /// <summary>Sends a pre-serialized raw response through the endpoint.</summary>
    /// <param name="payload">The serialized response bytes.</param>
    /// <param name="contentType">The content type of the payload.</param>
    /// <param name="headerContributor">Optional contributor of outbound headers.</param>
    /// <param name="cancellationToken">A token to cancel the send operation.</param>
    Task SendRawResponseAsync(
        ReadOnlyMemory<byte> payload,
        string contentType,
        IOutboundHeaderContributor? headerContributor,
        CancellationToken cancellationToken = default);
}
