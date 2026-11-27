using System.Globalization;
using System.Text;
using BareWire.Abstractions.Exceptions;
using BareWire.Transport.RabbitMQ.Internal;

namespace BareWire.Transport.RabbitMQ.Topology;

/// <summary>
/// Validation and queue-argument construction for delayed-redelivery level queues
/// (TTL + dead-letter cascade).
/// </summary>
internal static class DelayedRedeliveryTopology
{
    /// <summary>Broker limit of <c>x-message-ttl</c>: 2^32 - 1 milliseconds.</summary>
    internal const long MaxMessageTtlMilliseconds = 4_294_967_295L;

    /// <summary>Maximum number of intervals per endpoint; each interval is one replicated quorum queue.</summary>
    internal const int MaxIntervals = 20;

    // Strict encoder: an unpaired surrogate must be rejected, not silently counted as a replacement character.
    private static readonly UTF8Encoding StrictUtf8 =
        new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    /// <summary>
    /// Validates the settings and computes the declaration. Performs no side effects.
    /// </summary>
    /// <exception cref="BareWireConfigurationException">A setting violates a rule decidable without the broker.</exception>
    /// <exception cref="ArgumentOutOfRangeException">The strategy or a limit is out of range.</exception>
    internal static DelayedRedeliveryDeclaration CreateDeclaration(
        string endpointQueue,
        RabbitMqDelayedRedeliveryStrategy strategy,
        IReadOnlyList<TimeSpan> intervals,
        long? maxLength,
        long? maxLengthBytes)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(endpointQueue);
        ArgumentNullException.ThrowIfNull(intervals);

        if (!Enum.IsDefined(strategy))
        {
            throw new ArgumentOutOfRangeException(nameof(strategy), strategy,
                "Delayed redelivery strategy is not a defined value.");
        }

        if (maxLength is <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxLength), maxLength, "MaxLength must be positive.");
        }

        if (maxLengthBytes is <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxLengthBytes), maxLengthBytes,
                "MaxLengthBytes must be positive.");
        }

        if (endpointQueue.Contains(DelayedRedeliveryQueueName.Infix, StringComparison.Ordinal))
        {
            throw new BareWireConfigurationException(
                "DeclareDelayedRedelivery.EndpointQueue", endpointQueue,
                $"an endpoint queue name that does not contain '{DelayedRedeliveryQueueName.Infix}'");
        }

        // Defensive copy: later changes to the caller's collection must not alter the declaration.
        TimeSpan[] snapshot = [.. intervals];

        if (snapshot.Length is 0 or > MaxIntervals)
        {
            throw new BareWireConfigurationException(
                "DeclareDelayedRedelivery.Intervals",
                snapshot.Length.ToString(CultureInfo.InvariantCulture),
                $"between 1 and {MaxIntervals} intervals");
        }

        foreach (TimeSpan interval in snapshot)
        {
            ValidateInterval(interval);
        }

        bool cascade = strategy == RabbitMqDelayedRedeliveryStrategy.TtlDeadLetterCascade;

        if (!cascade && (maxLength is not null || maxLengthBytes is not null))
        {
            throw new BareWireConfigurationException(
                "DeclareDelayedRedelivery.MaxLength",
                optionValue: null,
                expectedValue: "no MaxLength / MaxLengthBytes (this strategy declares no level queues)");
        }

        var levelQueueNames = new string[cascade ? snapshot.Length : 0];
        var seen = new HashSet<string>(StringComparer.Ordinal);

        for (int i = 0; i < levelQueueNames.Length; i++)
        {
            string name = DelayedRedeliveryQueueName.Format(endpointQueue, snapshot[i]);

            if (!seen.Add(name))
            {
                throw new BareWireConfigurationException(
                    "DeclareDelayedRedelivery.Intervals", name,
                    "intervals that format to distinct level queue names");
            }

            int byteCount = CountUtf8Bytes(name);
            if (byteCount > DelayedRedeliveryQueueName.MaxQueueNameBytes)
            {
                throw new BareWireConfigurationException(
                    "DeclareDelayedRedelivery.EndpointQueue",
                    $"{byteCount} bytes",
                    $"a level queue name of at most {DelayedRedeliveryQueueName.MaxQueueNameBytes} UTF-8 bytes");
            }

            levelQueueNames[i] = name;
        }

        return new DelayedRedeliveryDeclaration(
            endpointQueue, strategy, snapshot, levelQueueNames, maxLength, maxLengthBytes);
    }

    /// <summary>Builds the arguments of one TTL + dead-letter level queue.</summary>
    internal static IReadOnlyDictionary<string, object> BuildLevelQueueArguments(
        string endpointQueue, TimeSpan interval, long? maxLength, long? maxLengthBytes)
    {
        var arguments = new Dictionary<string, object>
        {
            ["x-queue-type"] = "quorum",
            ["x-message-ttl"] = (long)interval.TotalMilliseconds,
            ["x-dead-letter-exchange"] = string.Empty,
            ["x-dead-letter-routing-key"] = endpointQueue,
            ["x-dead-letter-strategy"] = "at-least-once",
            ["x-overflow"] = "reject-publish",
        };

        if (maxLength is { } messages)
        {
            arguments["x-max-length"] = messages;
        }

        if (maxLengthBytes is { } bytes)
        {
            arguments["x-max-length-bytes"] = bytes;
        }

        return arguments;
    }

    /// <summary>Declares the level queues of a cascade declaration; a no-op for other strategies.</summary>
    internal static void Declare(RabbitMqTopologyConfigurator topology, DelayedRedeliveryDeclaration declaration)
    {
        ArgumentNullException.ThrowIfNull(topology);
        ArgumentNullException.ThrowIfNull(declaration);

        for (int i = 0; i < declaration.LevelQueueNames.Count; i++)
        {
            topology.DeclareQueue(
                declaration.LevelQueueNames[i],
                durable: true,
                autoDelete: false,
                arguments: BuildLevelQueueArguments(
                    declaration.EndpointQueue, declaration.Intervals[i], declaration.MaxLength, declaration.MaxLengthBytes));
        }
    }

    private static void ValidateInterval(TimeSpan interval)
    {
        string supplied = interval.ToString("c", CultureInfo.InvariantCulture);

        if (interval.Ticks <= 0)
        {
            throw new BareWireConfigurationException(
                "DeclareDelayedRedelivery.Intervals", supplied, "a positive interval");
        }

        if (interval.Ticks % TimeSpan.TicksPerSecond != 0)
        {
            throw new BareWireConfigurationException(
                "DeclareDelayedRedelivery.Intervals", supplied, "an interval of whole seconds");
        }

        if (interval.TotalMilliseconds > MaxMessageTtlMilliseconds)
        {
            throw new BareWireConfigurationException(
                "DeclareDelayedRedelivery.Intervals", supplied,
                $"an interval of at most {MaxMessageTtlMilliseconds} ms (the broker x-message-ttl limit)");
        }
    }

    private static int CountUtf8Bytes(string name)
    {
        try
        {
            return StrictUtf8.GetByteCount(name);
        }
        catch (EncoderFallbackException ex)
        {
            throw new BareWireConfigurationException(
                "DeclareDelayedRedelivery.EndpointQueue", optionValue: null,
                expectedValue: "a queue name that is valid Unicode (no unpaired surrogates)", innerException: ex);
        }
    }
}
