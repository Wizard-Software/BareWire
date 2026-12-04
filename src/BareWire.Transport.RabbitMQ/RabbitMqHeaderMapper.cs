using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text;
using BareWire.Abstractions.Transport;
using RabbitMQ.Client;

namespace BareWire.Transport.RabbitMQ;

/// <summary>
/// Maps AMQP message properties and headers to BareWire canonical headers, and vice versa.
/// Default AMQP ↔ BareWire mappings are always applied; a <see cref="RabbitMqHeaderMappingConfigurator"/>
/// can override or extend them.
/// </summary>
/// <remarks>
/// <para>
/// Headers with the reserved <c>BW-</c> prefix are transport-authoritative: they must originate either
/// from this transport itself or from an AMQP property this mapper maps by default, never from an
/// arbitrary raw header a publisher put on the wire. The one deliberate relaxation is the pair of
/// delayed redelivery counters (<c>BW-DelayedRedeliveryCount</c> and <c>BW-DelayedRedeliveryDeferrals</c>):
/// they travel on the wire between redelivery cycles, so they may come from the wire and stay untrusted.
/// </para>
/// <para>
/// On outbound, an unmapped <c>BW-</c>-prefixed header is never sent on the wire — the prefix is
/// compared case-insensitively (<see cref="StringComparison.OrdinalIgnoreCase"/>), so <c>bw-forged</c>
/// and <c>Bw-Forged</c> are stripped just like <c>BW-Forged</c>.
/// </para>
/// <para>
/// On inbound, an unmapped raw <c>BW-</c>-prefixed header is dropped (case-insensitive) without being
/// logged, with these exceptions, each compared using an exact, case-sensitive match: the mapping-epoch
/// header this transport itself stamps directly onto the AMQP headers dictionary; <c>BW-MessageType</c>
/// when the result does not already carry a message type — that is, when the AMQP <c>Type</c> property
/// (or a configured <c>MapMessageType</c> source) left it empty (the <c>Type</c> property always wins over
/// the raw header when both are present); and the two delayed redelivery counters
/// <c>BW-DelayedRedeliveryCount</c> and <c>BW-DelayedRedeliveryDeferrals</c>. The counters are kept even when
/// unmapped headers are ignored, a value longer than <see cref="MaxCounterValueLength"/> characters or of an
/// unsupported type is dropped, and a kept value stays untrusted: the consumer side clamps it when it reads it.
/// <c>BW-Redelivered</c> is never accepted from the wire — the consumer stamps it from the broker's own flag.
/// </para>
/// <para>
/// An explicit header mapping configured via <see cref="RabbitMqHeaderMappingConfigurator.MapHeader"/> —
/// including an identity mapping such as mapping <c>BW-TenantId</c> to itself — takes precedence over
/// this filter in both directions, and is the supported way to carry a custom <c>BW-</c>-prefixed header
/// through the broker.
/// </para>
/// <para>
/// The trace headers <c>traceparent</c>, <c>tracestate</c>, <c>baggage</c> and <c>MT-Activity-Id</c> are always
/// mapped 1:1 in both directions, even when unmapped headers are ignored, so a trace is neither cut on send nor
/// on receive. An explicit custom mapping of <c>tracestate</c>, <c>baggage</c> or <c>MT-Activity-Id</c> takes
/// precedence over that default (<c>traceparent</c> is always mapped 1:1 on inbound).
/// </para>
/// </remarks>
internal sealed class RabbitMqHeaderMapper
{
    // Reserved BareWire header prefix — see the trust-boundary remarks on the type above.
    private const string ReservedHeaderPrefix = "BW-";

    // Default AMQP property names used as source/destination keys in the custom-mapping lookup.
    private const string BwMessageId = "message-id";
    private const string BwCorrelationId = "correlation-id";
    private const string BwContentType = "content-type";
    private const string BwMessageType = "BW-MessageType";
    private const string BwTraceparent = "traceparent";

    // MassTransit's trace header (same W3C traceparent format). Mapped 1:1 on inbound so the consume
    // path can use it as the parent context; the normalized key is written regardless of wire casing.
    private const string MtActivityId = "MT-Activity-Id";

    // The rest of the W3C trace context written by the propagator next to traceparent.
    private const string Tracestate = "tracestate";
    private const string Baggage = "baggage";

    /// <summary>Name of the internal header the consumer stamps from the broker's <c>redelivered</c> flag.</summary>
    internal const string RedeliveredHeaderName = "BW-Redelivered";

    /// <summary>Value of <see cref="RedeliveredHeaderName"/> when the broker flagged the delivery as redelivered.</summary>
    internal const string RedeliveredHeaderValue = "true";

    /// <summary>Longest counter value read from the wire (the digit count of <see cref="int.MaxValue"/>).</summary>
    internal const int MaxCounterValueLength = 10;

    private const int CachedCounterValueCount = 100;

    // "0".."99"; private and never written after construction (the array itself is mutable — do not expose it).
    private static readonly string[] CachedCounterValues = CreateCachedCounterValues();

    private readonly RabbitMqHeaderMappingConfigurator? _config;

    internal RabbitMqHeaderMapper(RabbitMqHeaderMappingConfigurator? config = null)
    {
        _config = config;
    }

    /// <summary>
    /// Maps an inbound AMQP delivery's properties and headers to a BareWire header dictionary.
    /// </summary>
    /// <param name="properties">The AMQP properties from the delivery.</param>
    /// <returns>A dictionary of BareWire canonical header name → value.</returns>
    internal Dictionary<string, string> MapInbound(IReadOnlyBasicProperties properties)
    {
        ArgumentNullException.ThrowIfNull(properties);

        var result = new Dictionary<string, string>(StringComparer.Ordinal);

        // --- Standard AMQP properties → BareWire headers ---

        // MessageId
        if (!string.IsNullOrEmpty(properties.MessageId))
        {
            result[BwMessageId] = properties.MessageId;
        }

        // CorrelationId — may be overridden by a custom header mapping
        string correlationIdSource = _config?.CorrelationIdMapping ?? string.Empty;
        if (string.IsNullOrEmpty(correlationIdSource))
        {
            // Default: read from AMQP CorrelationId property
            if (!string.IsNullOrEmpty(properties.CorrelationId))
            {
                result[BwCorrelationId] = properties.CorrelationId;
            }
        }
        else
        {
            // Custom: read from AMQP Headers dictionary under the configured key
            string? customValue = ReadStringHeader(properties.Headers, correlationIdSource);
            if (customValue is not null)
            {
                result[BwCorrelationId] = customValue;
            }
        }

        // ContentType
        if (!string.IsNullOrEmpty(properties.ContentType))
        {
            result[BwContentType] = properties.ContentType;
        }

        // ReplyTo — response queue name for request-response pattern
        if (!string.IsNullOrEmpty(properties.ReplyTo))
        {
            result["ReplyTo"] = properties.ReplyTo;
        }

        // MessageType (Type property) — may be overridden by a custom header mapping
        string messageTypeSource = _config?.MessageTypeMapping ?? string.Empty;
        if (string.IsNullOrEmpty(messageTypeSource))
        {
            // Default: read from AMQP Type property
            if (!string.IsNullOrEmpty(properties.Type))
            {
                result[BwMessageType] = properties.Type;
            }
        }
        else
        {
            // Custom: read from AMQP Headers dictionary under the configured key
            string? customValue = ReadStringHeader(properties.Headers, messageTypeSource);
            if (customValue is not null)
            {
                result[BwMessageType] = customValue;
            }
        }

        // --- AMQP Headers dictionary ---
        if (properties.Headers is not null && properties.Headers.Count > 0)
        {
            bool ignoreUnmapped = _config?.ShouldIgnoreUnmapped ?? false;
            IReadOnlyDictionary<string, string>? customMappings = _config?.CustomMappings;

            foreach (KeyValuePair<string, object?> entry in properties.Headers)
            {
                if (entry.Value is null)
                {
                    continue;
                }

                string rawKey = entry.Key;

                // traceparent is always mapped 1:1 by default
                if (rawKey.Equals(BwTraceparent, StringComparison.OrdinalIgnoreCase))
                {
                    result[BwTraceparent] = ConvertHeaderValue(entry.Value);
                    continue;
                }

                // Check if there is a reverse custom mapping (transport header → BareWire header)
                // Custom mappings are stored as bareWire → transport, so we need reverse lookup.
                string? bareWireKey = FindBareWireKeyForTransportHeader(customMappings, rawKey);

                if (bareWireKey is not null)
                {
                    result[bareWireKey] = ConvertHeaderValue(entry.Value);
                }
                else if (TryGetTraceHeaderKey(rawKey, out string? traceKey))
                {
                    // Placed after the custom-mapping lookup so an explicit user mapping of this header wins.
                    // Like traceparent, it is kept even when unmapped headers are ignored; the normalized key is
                    // written regardless of wire casing.
                    result[traceKey] = ConvertHeaderValue(entry.Value);
                }
                else if (IsReservedHeader(rawKey))
                {
                    if (IsDelayedRedeliveryCounterHeader(rawKey))
                    {
                        // Kept whatever IgnoreUnmapped says; bounded, still untrusted (clamped by the core parser).
                        if (TryReadCounterValue(entry.Value, out string? counter))
                        {
                            result[rawKey] = counter;
                        }
                    }
                    else if (IsAcceptedReservedWireHeader(rawKey, result) && !ignoreUnmapped)
                    {
                        result[rawKey] = ConvertHeaderValue(entry.Value);
                    }

                    // else: unmapped reserved BareWire header supplied by the publisher, not stamped by this
                    // transport — dropped so it cannot masquerade as transport-authoritative metadata.
                    // The value is intentionally never decoded here: dropped headers must not pay the
                    // conversion cost.
                }
                else if (!ignoreUnmapped)
                {
                    // Passthrough: no mapping defined but we are not filtering
                    result[rawKey] = ConvertHeaderValue(entry.Value);
                }
                // else: ignoreUnmapped=true and no mapping found → drop header
            }
        }

        return result;
    }

    /// <summary>
    /// Maps BareWire canonical headers to AMQP <see cref="BasicProperties"/> and a headers dictionary.
    /// </summary>
    /// <param name="bareWireHeaders">The BareWire headers from the outbound message.</param>
    /// <returns>
    /// A tuple of the populated <see cref="BasicProperties"/> and the AMQP headers dictionary
    /// (for non-property headers).
    /// </returns>
    internal (BasicProperties Props, Dictionary<string, object?> Headers) MapOutbound(
        IReadOnlyDictionary<string, string> bareWireHeaders)
    {
        ArgumentNullException.ThrowIfNull(bareWireHeaders);

        var props = new BasicProperties();
        var amqpHeaders = new Dictionary<string, object?>(StringComparer.Ordinal);

        bool ignoreUnmapped = _config?.ShouldIgnoreUnmapped ?? false;
        IReadOnlyDictionary<string, string>? customMappings = _config?.CustomMappings;

        // Resolve effective source key for correlation-id (may be custom)
        string correlationIdTransport = _config?.CorrelationIdMapping ?? string.Empty;
        // Resolve effective source key for message-type (may be custom)
        string messageTypeTransport = _config?.MessageTypeMapping ?? string.Empty;

        foreach (KeyValuePair<string, string> header in bareWireHeaders)
        {
            string bwKey = header.Key;
            string value = header.Value;

            // Map well-known BareWire headers to AMQP properties first
            if (bwKey.Equals(BwMessageId, StringComparison.Ordinal))
            {
                props.MessageId = value;
                continue;
            }

            if (bwKey.Equals(BwCorrelationId, StringComparison.Ordinal))
            {
                if (string.IsNullOrEmpty(correlationIdTransport))
                {
                    // Default: AMQP CorrelationId property
                    props.CorrelationId = value;
                }
                else
                {
                    // Custom: put into headers under the configured transport key
                    amqpHeaders[correlationIdTransport] = value;
                }
                continue;
            }

            if (bwKey.Equals(BwContentType, StringComparison.Ordinal))
            {
                props.ContentType = value;
                continue;
            }

            if (bwKey.Equals(BwMessageType, StringComparison.Ordinal))
            {
                if (string.IsNullOrEmpty(messageTypeTransport))
                {
                    // Default: AMQP Type property
                    props.Type = value;
                }
                else
                {
                    // Custom: put into headers under the configured transport key
                    amqpHeaders[messageTypeTransport] = value;
                }
                continue;
            }

            if (bwKey.Equals("ReplyTo", StringComparison.Ordinal))
            {
                props.ReplyTo = value;
                continue;
            }

            // Check explicit custom mappings (BareWire → transport header name).
            // This must happen BEFORE the BW- skip guard so that user-defined BW-* headers
            // with an explicit mapping are still forwarded under their transport name.
            if (customMappings is not null && customMappings.TryGetValue(bwKey, out string? transportKey))
            {
                amqpHeaders[transportKey] = value;
                continue;
            }

            // Trace headers are always sent, even when unmapped headers are ignored — dropping them would cut
            // the trace at this hop.
            if (bwKey.Equals(BwTraceparent, StringComparison.OrdinalIgnoreCase) || TryGetTraceHeaderKey(bwKey, out _))
            {
                amqpHeaders[bwKey] = value;
                continue;
            }

            // Skip remaining reserved BareWire headers (case-insensitive) — only the transport stamps
            // them on the wire.
            if (IsReservedHeader(bwKey))
            {
                continue;
            }

            // No explicit mapping and not an internal BareWire header
            if (!ignoreUnmapped)
            {
                // Passthrough: include as-is in AMQP headers dictionary
                amqpHeaders[bwKey] = value;
            }
            // else: ignoreUnmapped=true → drop
        }

        return (props, amqpHeaders);
    }

    /// <summary>
    /// Maps the headers of a delayed redelivery copy: the regular <see cref="MapOutbound"/> mapping (which never
    /// sends the counter headers), then stamps the two delayed redelivery counters on the AMQP headers and marks
    /// the message persistent. Only the transport stamps the counters.
    /// </summary>
    /// <param name="bareWireHeaders">The copy headers, typically from <c>DelayedRedeliveryCopyHeaders.Build</c>.</param>
    /// <param name="level">The delayed redelivery level of the copy; must not be negative.</param>
    /// <param name="deferrals">The deferral count of the copy; must not be negative.</param>
    internal (BasicProperties Props, Dictionary<string, object?> Headers) MapOutboundForDelayedRedelivery(
        IReadOnlyDictionary<string, string> bareWireHeaders,
        int level,
        int deferrals)
    {
        (BasicProperties props, Dictionary<string, object?> headers) = MapOutbound(bareWireHeaders);

        headers[DelayedRedeliveryHeaders.Count] = CounterHeaderValue(level);
        headers[DelayedRedeliveryHeaders.Deferrals] = CounterHeaderValue(deferrals);
        props.DeliveryMode = DeliveryModes.Persistent;

        return (props, headers);
    }

    // Returns the normalized name of a trace header that is passed through 1:1 whatever the IgnoreUnmapped setting
    // (traceparent has its own, earlier inbound branch). Compared case-insensitively.
    private static bool TryGetTraceHeaderKey(
        string key,
        [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out string? normalizedKey)
    {
        normalizedKey = key.Equals(MtActivityId, StringComparison.OrdinalIgnoreCase) ? MtActivityId
            : key.Equals(Tracestate, StringComparison.OrdinalIgnoreCase) ? Tracestate
            : key.Equals(Baggage, StringComparison.OrdinalIgnoreCase) ? Baggage
            : null;
        return normalizedKey is not null;
    }

    // Returns whether the key carries the reserved BareWire prefix, compared case-insensitively.
    private static bool IsReservedHeader(string key) =>
        key.StartsWith(ReservedHeaderPrefix, StringComparison.OrdinalIgnoreCase);

    // Returns whether an unmapped reserved header is nonetheless accepted from the raw AMQP headers
    // dictionary: either the mapping-epoch header this transport stamps itself (bypassing MapOutbound),
    // or BW-MessageType when the result does not already carry a message type (the AMQP Type property,
    // mapped earlier, always wins). Both comparisons are exact-case — a letter-case variant is not
    // accepted and falls through to the drop branch.
    private static bool IsAcceptedReservedWireHeader(string key, Dictionary<string, string> result) =>
        key.Equals(RabbitMqTransportAdapter.MappingEpochHeaderName, StringComparison.Ordinal) ||
        (key.Equals(BwMessageType, StringComparison.Ordinal) && !result.ContainsKey(BwMessageType));

    /// <summary>
    /// Returns the header value for a delayed redelivery counter written by the transport itself: a shared
    /// pre-allocated instance for 0..99, a formatted string otherwise.
    /// </summary>
    /// <param name="count">The counter value; must not be negative.</param>
    internal static object CounterHeaderValue(int count)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(count);
        return count < CachedCounterValueCount
            ? CachedCounterValues[count]
            : count.ToString(CultureInfo.InvariantCulture);
    }

    private static string[] CreateCachedCounterValues()
    {
        var values = new string[CachedCounterValueCount];
        for (int i = 0; i < values.Length; i++)
        {
            values[i] = i.ToString(CultureInfo.InvariantCulture);
        }

        return values;
    }

    // Exact-case comparison: a letter-case variant of a counter name is an ordinary dropped BW-* header.
    private static bool IsDelayedRedeliveryCounterHeader(string key) =>
        key.Equals(DelayedRedeliveryHeaders.Count, StringComparison.Ordinal) ||
        key.Equals(DelayedRedeliveryHeaders.Deferrals, StringComparison.Ordinal);

    // Type checks in this order: string -> byte[] -> ISpanFormattable -> anything else dropped. The stackalloc
    // lives only here (never inside the MapInbound loop). Returns false (header dropped) when the value is longer
    // than MaxCounterValueLength (string: chars, byte[]: bytes, ISpanFormattable: formatted chars) or of any other
    // type (dropped without decoding, no ToString()). A canonical 1-2 digit value (no leading zero, except "0")
    // maps to the shared cached instance; anything else, e.g. "07", is passed on verbatim as a new string.
    private static bool TryReadCounterValue(object value, [NotNullWhen(true)] out string? counter)
    {
        switch (value)
        {
            case string text:
                counter = text;
                return text.Length <= MaxCounterValueLength;

            case byte[] bytes:
                if (bytes.Length > MaxCounterValueLength)
                {
                    counter = null;
                    return false;
                }

                counter = TryGetCachedBytes(bytes, out string? cachedFromBytes)
                    ? cachedFromBytes
                    : Encoding.UTF8.GetString(bytes);
                return true;

            case ISpanFormattable formattable:
                Span<char> buffer = stackalloc char[MaxCounterValueLength];
                if (!formattable.TryFormat(buffer, out int written, default, CultureInfo.InvariantCulture))
                {
                    counter = null;
                    return false;
                }

                ReadOnlySpan<char> formatted = buffer[..written];
                counter = TryGetCachedChars(formatted, out string? cachedFromChars)
                    ? cachedFromChars
                    : new string(formatted);
                return true;

            default:
                counter = null;
                return false;
        }
    }

    // One digit ("0".."9") or two digits with a non-zero first digit ("10".."99") → the shared instance.
    private static bool TryGetCachedChars(ReadOnlySpan<char> digits, [NotNullWhen(true)] out string? cached)
    {
        cached = null;
        if (digits.Length == 1 && char.IsAsciiDigit(digits[0]))
        {
            cached = CachedCounterValues[digits[0] - '0'];
        }
        else if (digits.Length == 2 && digits[0] is >= '1' and <= '9' && char.IsAsciiDigit(digits[1]))
        {
            cached = CachedCounterValues[((digits[0] - '0') * 10) + (digits[1] - '0')];
        }

        return cached is not null;
    }

    private static bool TryGetCachedBytes(ReadOnlySpan<byte> digits, [NotNullWhen(true)] out string? cached)
    {
        cached = null;
        if (digits.Length == 1 && digits[0] is >= (byte)'0' and <= (byte)'9')
        {
            cached = CachedCounterValues[digits[0] - '0'];
        }
        else if (digits.Length == 2 && digits[0] is >= (byte)'1' and <= (byte)'9' && digits[1] is >= (byte)'0' and <= (byte)'9')
        {
            cached = CachedCounterValues[((digits[0] - '0') * 10) + (digits[1] - '0')];
        }

        return cached is not null;
    }

    private static string? ReadStringHeader(IDictionary<string, object?>? headers, string key)
    {
        if (headers is null)
        {
            return null;
        }

        if (!headers.TryGetValue(key, out object? raw) || raw is null)
        {
            return null;
        }

        return ConvertHeaderValue(raw);
    }

    private static string ConvertHeaderValue(object value) =>
        value switch
        {
            string s => s,
            byte[] bytes => Encoding.UTF8.GetString(bytes),
            _ => value.ToString() ?? string.Empty,
        };

    private static string? FindBareWireKeyForTransportHeader(
        IReadOnlyDictionary<string, string>? customMappings,
        string transportKey)
    {
        if (customMappings is null)
        {
            return null;
        }

        // customMappings is bareWire → transport; we need transport → bareWire (reverse lookup)
        foreach (KeyValuePair<string, string> mapping in customMappings)
        {
            if (mapping.Value.Equals(transportKey, StringComparison.OrdinalIgnoreCase))
            {
                return mapping.Key;
            }
        }

        return null;
    }
}
