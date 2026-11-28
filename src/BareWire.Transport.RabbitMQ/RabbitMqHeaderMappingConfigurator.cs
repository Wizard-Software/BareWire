using System.Diagnostics.CodeAnalysis;
using BareWire.Abstractions.Exceptions;
using BareWire.Abstractions.Headers;
using BareWire.Abstractions.Transport;

namespace BareWire.Transport.RabbitMQ;

/// <summary>
/// Accumulates header mapping configuration and exposes the result as immutable state.
/// Custom mappings override default AMQP ↔ BareWire mappings.
/// </summary>
internal sealed class RabbitMqHeaderMappingConfigurator : IHeaderMappingConfigurator
{
    private readonly Dictionary<string, string> _customMappings =
        new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// The transport header name that carries the correlation ID.
    /// <see langword="null"/> means the default (<c>IBasicProperties.CorrelationId</c>) is used.
    /// </summary>
    internal string? CorrelationIdMapping { get; private set; }

    /// <summary>
    /// The transport header name that carries the message type discriminator.
    /// <see langword="null"/> means the default (<c>IBasicProperties.Type</c>) is used.
    /// </summary>
    internal string? MessageTypeMapping { get; private set; }

    /// <summary>
    /// Custom header name mappings: BareWire canonical name → transport header name.
    /// </summary>
    internal IReadOnlyDictionary<string, string> CustomMappings => _customMappings;

    /// <summary>
    /// When <see langword="true"/>, only explicitly mapped headers pass through (whitelist mode).
    /// Default is <see langword="false"/> (passthrough all headers).
    /// </summary>
    internal bool ShouldIgnoreUnmapped { get; private set; }

    /// <inheritdoc />
    /// <exception cref="BareWireConfigurationException">
    /// <paramref name="headerName"/> is a header only the transport may write (the delayed redelivery counters,
    /// <c>BW-Redelivered</c> or <c>BW-RedeliveryCount</c>).
    /// </exception>
    public void MapCorrelationId(string headerName)
    {
        ArgumentException.ThrowIfNullOrEmpty(headerName);
        ThrowIfTransportOwned(headerName, headerName);
        CorrelationIdMapping = headerName;
    }

    /// <inheritdoc />
    /// <exception cref="BareWireConfigurationException">
    /// <paramref name="headerName"/> is a header only the transport may write (the delayed redelivery counters,
    /// <c>BW-Redelivered</c> or <c>BW-RedeliveryCount</c>).
    /// </exception>
    public void MapMessageType(string headerName)
    {
        ArgumentException.ThrowIfNullOrEmpty(headerName);
        ThrowIfTransportOwned(headerName, headerName);
        MessageTypeMapping = headerName;
    }

    /// <inheritdoc />
    /// <exception cref="BareWireConfigurationException">
    /// Either name is a header only the transport may write (the delayed redelivery counters,
    /// <c>BW-Redelivered</c> or <c>BW-RedeliveryCount</c>); the comparison ignores letter case.
    /// </exception>
    public void MapHeader(string bareWireHeader, string transportHeader)
    {
        ArgumentException.ThrowIfNullOrEmpty(bareWireHeader);
        ArgumentException.ThrowIfNullOrEmpty(transportHeader);
        if (IsTransportOwnedHeader(bareWireHeader) || IsTransportOwnedHeader(transportHeader))
        {
            ThrowTransportOwned($"{bareWireHeader} -> {transportHeader}");
        }

        _customMappings[bareWireHeader] = transportHeader;
    }

    /// <inheritdoc />
    public void IgnoreUnmappedHeaders(bool ignore = true)
    {
        ShouldIgnoreUnmapped = ignore;
    }

    // The in-memory transport's redelivery signal. The core reads it (next to BW-Redelivered) to decide whether a
    // delivery is a redelivery, so a mapping onto it would let a producer forge the redelivered marker.
    private const string InMemoryRedeliveryCountHeaderName = "BW-RedeliveryCount";

    // Headers written only by the transport: the delayed redelivery counters (on republish), the redelivered
    // flag (stamped by the consumer) and the in-memory redelivery count. A mapping naming one of them would let a
    // publisher-controlled wire header be mapped onto it, or let the outbound path write it.
    private static bool IsTransportOwnedHeader(string name) =>
        name.Equals(DelayedRedeliveryHeaders.Count, StringComparison.OrdinalIgnoreCase) ||
        name.Equals(DelayedRedeliveryHeaders.Deferrals, StringComparison.OrdinalIgnoreCase) ||
        name.Equals(RabbitMqHeaderMapper.RedeliveredHeaderName, StringComparison.OrdinalIgnoreCase) ||
        name.Equals(InMemoryRedeliveryCountHeaderName, StringComparison.OrdinalIgnoreCase);

    private static void ThrowIfTransportOwned(string name, string configuredValue)
    {
        if (IsTransportOwnedHeader(name))
        {
            ThrowTransportOwned(configuredValue);
        }
    }

    [DoesNotReturn]
    private static void ThrowTransportOwned(string configuredValue) =>
        throw new BareWireConfigurationException(
            "HeaderMapping",
            configuredValue,
            "a header other than BW-DelayedRedeliveryCount, BW-DelayedRedeliveryDeferrals and BW-Redelivered; " +
            "these headers are written only by the transport");
}
