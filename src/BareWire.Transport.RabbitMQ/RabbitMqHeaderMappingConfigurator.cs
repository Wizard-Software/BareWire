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
    /// <c>BW-Redelivered</c> or <c>BW-RedeliveryCount</c>) or a header the broker interprets
    /// (<c>x-opt-delivery-time</c>, <c>CC</c> or <c>BCC</c>) or writes itself (<c>x-death</c>,
    /// <c>x-first-death-*</c>, <c>x-last-death-*</c>, <c>x-delivery-count</c> or <c>x-received-from</c>).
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
    /// <c>BW-Redelivered</c> or <c>BW-RedeliveryCount</c>) or a header the broker interprets
    /// (<c>x-opt-delivery-time</c>, <c>CC</c> or <c>BCC</c>) or writes itself (<c>x-death</c>,
    /// <c>x-first-death-*</c>, <c>x-last-death-*</c>, <c>x-delivery-count</c> or <c>x-received-from</c>).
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
    /// <c>BW-Redelivered</c> or <c>BW-RedeliveryCount</c>) or a header the broker interprets
    /// (<c>x-opt-delivery-time</c>, <c>CC</c> or <c>BCC</c>) or writes itself (<c>x-death</c>,
    /// <c>x-first-death-*</c>, <c>x-last-death-*</c>, <c>x-delivery-count</c> or <c>x-received-from</c>); the
    /// comparison ignores letter case.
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

    // Broker-interpreted AMQP headers: x-opt-delivery-time delays the message and CC/BCC add routing keys. A mapping
    // onto one would restore a producer-set wire value under the BareWire name and write it back on the delayed
    // redelivery copy, delaying it differently from the cascade level or routing it to extra queues. The name
    // comparison ignores letter case like the rest of the guard (the copy strips them case-insensitively too),
    // although AMQP header names are case-sensitive: the stricter rule is the safe one.
    private const string BrokerDeliveryTimeHeaderName = "x-opt-delivery-time";
    private const string BrokerCarbonCopyHeaderName = "CC";
    private const string BrokerBlindCarbonCopyHeaderName = "BCC";

    // Headers the broker writes itself: dead-lettering history (x-death and the x-first-death-* / x-last-death-*
    // summaries), the quorum queue delivery count and the shovel/federation origin. A mapping onto one would let a
    // producer-set wire value pose as broker state on the delayed redelivery copy and falsify the broker's own
    // counters and diagnostics.
    private const string BrokerDeathHeaderName = "x-death";
    private const string BrokerDeliveryCountHeaderName = "x-delivery-count";
    private const string BrokerReceivedFromHeaderName = "x-received-from";
    private const string BrokerFirstDeathHeaderPrefix = "x-first-death-";
    private const string BrokerLastDeathHeaderPrefix = "x-last-death-";

    // Headers a mapping may not name: those written only by the transport (the delayed redelivery counters on
    // republish, the redelivered flag stamped by the consumer, the in-memory redelivery count) and those the broker
    // interprets or writes. A mapping naming one would let a publisher-controlled wire header be mapped onto it, or
    // let the outbound path write it.
    private static bool IsTransportOwnedHeader(string name) =>
        name.Equals(DelayedRedeliveryHeaders.Count, StringComparison.OrdinalIgnoreCase) ||
        name.Equals(DelayedRedeliveryHeaders.Deferrals, StringComparison.OrdinalIgnoreCase) ||
        name.Equals(RabbitMqHeaderMapper.RedeliveredHeaderName, StringComparison.OrdinalIgnoreCase) ||
        name.Equals(InMemoryRedeliveryCountHeaderName, StringComparison.OrdinalIgnoreCase) ||
        name.Equals(BrokerDeliveryTimeHeaderName, StringComparison.OrdinalIgnoreCase) ||
        name.Equals(BrokerCarbonCopyHeaderName, StringComparison.OrdinalIgnoreCase) ||
        name.Equals(BrokerBlindCarbonCopyHeaderName, StringComparison.OrdinalIgnoreCase) ||
        name.Equals(BrokerDeathHeaderName, StringComparison.OrdinalIgnoreCase) ||
        name.Equals(BrokerDeliveryCountHeaderName, StringComparison.OrdinalIgnoreCase) ||
        name.Equals(BrokerReceivedFromHeaderName, StringComparison.OrdinalIgnoreCase) ||
        name.StartsWith(BrokerFirstDeathHeaderPrefix, StringComparison.OrdinalIgnoreCase) ||
        name.StartsWith(BrokerLastDeathHeaderPrefix, StringComparison.OrdinalIgnoreCase);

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
            "a header other than the transport-owned BW-DelayedRedeliveryCount, BW-DelayedRedeliveryDeferrals, " +
            "BW-Redelivered and BW-RedeliveryCount, the broker-interpreted x-opt-delivery-time, CC and BCC, and " +
            "the broker-written x-death, x-first-death-*, x-last-death-*, x-delivery-count and x-received-from");
}
