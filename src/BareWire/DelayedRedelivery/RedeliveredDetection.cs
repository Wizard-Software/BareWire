namespace BareWire.DelayedRedelivery;

/// <summary>
/// The single rule deciding whether an inbound delivery is a redelivery, from headers a transport stamps itself.
/// The core keeps its own copy of the header names (it has no reference to the transports); unit tests
/// cross-check each copy against the transport constant it mirrors.
/// </summary>
internal static class RedeliveredDetection
{
    /// <summary>RabbitMQ marker, stamped only when the broker flags the delivery as redelivered. Mirrors the RabbitMQ mapper constant.</summary>
    internal const string RedeliveredHeaderName = "BW-Redelivered";

    /// <summary>In-memory redelivery counter. Mirrors the in-memory transport constant.</summary>
    internal const string InMemoryRedeliveryCountHeaderName = "BW-RedeliveryCount";

    /// <summary>
    /// Returns <see langword="true"/> when the <c>BW-Redelivered</c> header is present, or the
    /// <c>BW-RedeliveryCount</c> header parses to a value above zero. Allocation-free and never throws.
    /// </summary>
    /// <param name="headers">The inbound message headers.</param>
    /// <returns>Whether the delivery is a redelivery.</returns>
    internal static bool IsRedelivered(IReadOnlyDictionary<string, string> headers)
    {
        ArgumentNullException.ThrowIfNull(headers);

        if (headers.ContainsKey(RedeliveredHeaderName))
        {
            return true;
        }

        return headers.TryGetValue(InMemoryRedeliveryCountHeaderName, out string? value)
               && DelayedRedeliveryCounter.Read(value, int.MaxValue) > 0;
    }
}
