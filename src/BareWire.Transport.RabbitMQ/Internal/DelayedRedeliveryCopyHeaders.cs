using BareWire.Abstractions.Transport;

namespace BareWire.Transport.RabbitMQ.Internal;

/// <summary>
/// Builds the header set of a delayed redelivery copy: removes broker-added and transport-state headers and
/// computes the deferral counter, with the same semantics as the in-memory transport.
/// </summary>
internal static class DelayedRedeliveryCopyHeaders
{
    private const string FirstDeathPrefix = "x-first-death-";
    private const string LastDeathPrefix = "x-last-death-";

    private static readonly string[] RemovedNames =
    [
        "x-death",
        "x-delivery-count",
        "x-opt-delivery-time",
        "x-received-from",
        "CC",
        "BCC",
        RabbitMqHeaderMapper.RedeliveredHeaderName,
        "BW-ConsumerChannelId",
        "BW-RedeliveryCount",
        RabbitMqTransportAdapter.MappingEpochHeaderName,
        "BW-RoutingKey",
        "BW-Exchange",
        DelayedRedeliveryHeaders.Count,
        DelayedRedeliveryHeaders.Deferrals,
    ];

    /// <summary>
    /// Copies <paramref name="source"/> without broker and transport-state headers (case-insensitive) and returns
    /// the deferral count for the copy. <c>Deferrals</c> is the incremented stored count (saturating) when
    /// <paramref name="level"/> equals the stored level, otherwise 0. <paramref name="source"/> is not mutated.
    /// </summary>
    /// <param name="source">The headers of the delivery being redelivered.</param>
    /// <param name="level">The level of the copy; at least 1.</param>
    internal static (Dictionary<string, string> Headers, int Deferrals) Build(
        IReadOnlyDictionary<string, string> source,
        int level)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentOutOfRangeException.ThrowIfLessThan(level, 1);

        int storedLevel = 0;
        int storedDeferrals = 0;
        var headers = new Dictionary<string, string>(source.Count, StringComparer.Ordinal);

        foreach (KeyValuePair<string, string> entry in source)
        {
            if (entry.Key.Equals(DelayedRedeliveryHeaders.Count, StringComparison.Ordinal))
            {
                storedLevel = ReadCounter(entry.Value);
            }
            else if (entry.Key.Equals(DelayedRedeliveryHeaders.Deferrals, StringComparison.Ordinal))
            {
                storedDeferrals = ReadCounter(entry.Value);
            }

            if (!IsBrokerHeader(entry.Key))
            {
                headers[entry.Key] = entry.Value;
            }
        }

        int deferrals = level == storedLevel
            ? (storedDeferrals == int.MaxValue ? int.MaxValue : storedDeferrals + 1)
            : 0;

        return (headers, deferrals);
    }

    /// <summary>
    /// Returns whether <paramref name="name"/> is a broker-added or transport-state header that a copy must not
    /// carry (case-insensitive).
    /// </summary>
    internal static bool IsBrokerHeader(string name)
    {
        ArgumentNullException.ThrowIfNull(name);

        if (name.StartsWith(FirstDeathPrefix, StringComparison.OrdinalIgnoreCase) ||
            name.StartsWith(LastDeathPrefix, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        foreach (string removed in RemovedNames)
        {
            if (name.Equals(removed, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    // Same grammar as the core counter reader (the transport depends only on Abstractions): ASCII digits only,
    // anything else (including empty) is 0, overflow saturates at int.MaxValue.
    private static int ReadCounter(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return 0;
        }

        long accumulator = 0;
        bool saturated = false;

        foreach (char c in value)
        {
            if (!char.IsAsciiDigit(c))
            {
                return 0;
            }

            if (saturated)
            {
                continue;
            }

            accumulator = (accumulator * 10) + (c - '0');
            if (accumulator > int.MaxValue)
            {
                saturated = true;
            }
        }

        return saturated ? int.MaxValue : (int)accumulator;
    }
}
