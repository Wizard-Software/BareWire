using System.Diagnostics;
using System.Diagnostics.Metrics;

namespace BareWire.Observability;

internal sealed class BareWireMetrics : IDisposable
{
    private readonly Meter _meter;

    private readonly Counter<long> _published;
    private readonly Counter<long> _consumed;
    private readonly Counter<long> _failed;
    private readonly Counter<long> _retried;
    private readonly Counter<long> _deadLettered;
    private readonly Counter<long> _publishRejected;
    private readonly Counter<long> _publishIntercepted;

    private readonly Counter<long> _redeliveryScheduled;
    private readonly Counter<long> _redeliveryExhausted;
    private readonly Counter<long> _redeliveryFailed;
    private readonly Counter<long> _redeliveryDeferred;

    // Matches the limit of delayed redelivery levels enforced by the core. Levels above it are boxed on demand,
    // which only happens while a listener is attached.
    private const int MaxCachedLevel = 20;

    // Immutable, 0..MaxCachedLevel, filled once by the static initializer and never written afterwards.
    private static readonly object[] BoxedLevels = CreateBoxedLevels();

    private readonly Histogram<double> _duration;
    private readonly Histogram<long> _size;

    private readonly UpDownCounter<long> _inflight;
    private readonly UpDownCounter<long> _inflightBytes;
    private readonly UpDownCounter<long> _publishPending;

    internal BareWireMetrics(IMeterFactory meterFactory)
    {
        _meter = meterFactory.Create("BareWire");

        _published = _meter.CreateCounter<long>(
            "barewire.messages.published",
            unit: null,
            description: "Number of messages published");

        _consumed = _meter.CreateCounter<long>(
            "barewire.messages.consumed",
            unit: null,
            description: "Number of messages consumed");

        _failed = _meter.CreateCounter<long>(
            "barewire.messages.failed",
            unit: null,
            description: "Number of message processing failures");

        _retried = _meter.CreateCounter<long>(
            "barewire.messages.retried",
            unit: null,
            description: "Number of message processing retry attempts");

        _deadLettered = _meter.CreateCounter<long>(
            "barewire.messages.dead_lettered",
            unit: null,
            description: "Number of messages moved to dead-letter queue");

        _publishRejected = _meter.CreateCounter<long>(
            "barewire.publish.rejected",
            unit: null,
            description: "Number of messages discarded by a full outgoing channel or not confirmed by the transport");

        _publishIntercepted = _meter.CreateCounter<long>(
            "barewire.publish.intercepted",
            unit: null,
            description: "Number of outbound messages captured by an outbound message interceptor (e.g. the transactional outbox)");

        _redeliveryScheduled = _meter.CreateCounter<long>(
            "barewire.messages.redelivery_scheduled",
            unit: null,
            description: "Number of messages scheduled for delayed redelivery");

        _redeliveryExhausted = _meter.CreateCounter<long>(
            "barewire.messages.redelivery_exhausted",
            unit: null,
            description: "Number of messages whose delayed redelivery levels or deferrals were exhausted");

        _redeliveryFailed = _meter.CreateCounter<long>(
            "barewire.messages.redelivery_failed",
            unit: null,
            description: "Number of failed attempts to schedule a delayed redelivery");

        _redeliveryDeferred = _meter.CreateCounter<long>(
            "barewire.messages.redelivery_deferred",
            unit: null,
            description: "Number of messages deferred to a later delayed redelivery because their inbox claim was still active");

        _duration = _meter.CreateHistogram<double>(
            "barewire.message.duration",
            unit: "ms",
            description: "Message handler processing duration");

        _size = _meter.CreateHistogram<long>(
            "barewire.message.size",
            unit: "By",
            description: "Serialized message payload size");

        _inflight = _meter.CreateUpDownCounter<long>(
            "barewire.messages.inflight",
            unit: null,
            description: "Number of messages currently in-flight per endpoint");

        _inflightBytes = _meter.CreateUpDownCounter<long>(
            "barewire.messages.inflight.bytes",
            unit: "By",
            description: "Total bytes currently in-flight per endpoint");

        _publishPending = _meter.CreateUpDownCounter<long>(
            "barewire.publish.pending",
            unit: null,
            description: "Number of messages pending dispatch in the bounded outgoing channel");
    }

    internal void RecordPublish(string endpoint, string messageType, int messageSize)
    {
        var tags = new TagList
        {
            { "endpoint", endpoint },
            { "message_type", messageType }
        };

        _published.Add(1, tags);
        _size.Record(messageSize, tags);
    }

    internal void RecordConsume(string endpoint, string messageType, double durationMs, int messageSize)
    {
        var tags = new TagList
        {
            { "endpoint", endpoint },
            { "message_type", messageType }
        };

        _consumed.Add(1, tags);
        _duration.Record(durationMs, tags);
        _size.Record(messageSize, tags);
    }

    internal void RecordFailure(string endpoint, string messageType, string errorType)
    {
        var tags = new TagList
        {
            { "endpoint", endpoint },
            { "message_type", messageType },
            { "error_type", errorType }
        };

        _failed.Add(1, tags);
    }

    internal void RecordRetryAttempt(string endpoint, string messageType, string errorType)
    {
        var tags = new TagList
        {
            { "endpoint", endpoint },
            { "message_type", messageType },
            { "error_type", errorType }
        };

        _retried.Add(1, tags);
    }

    internal void RecordDeadLetter(string endpoint, string messageType)
    {
        var tags = new TagList
        {
            { "endpoint", endpoint },
            { "message_type", messageType }
        };

        _deadLettered.Add(1, tags);
    }

    internal void RecordInflight(string endpoint, string messageType, int delta, int bytesDelta)
    {
        var messageTags = new TagList
        {
            { "endpoint", endpoint },
            { "message_type", messageType }
        };

        var endpointTags = new TagList
        {
            { "endpoint", endpoint }
        };

        _inflight.Add(delta, messageTags);
        _inflightBytes.Add(bytesDelta, endpointTags);
    }

    internal void RecordPublishPending(string endpoint, int delta)
    {
        var tags = new TagList
        {
            { "endpoint", endpoint }
        };

        _publishPending.Add(delta, tags);
    }

    internal void RecordPublishRejected(string endpoint, string messageType)
    {
        var tags = new TagList
        {
            { "endpoint", endpoint },
            { "message_type", messageType }
        };

        _publishRejected.Add(1, tags);
    }

    internal void RecordPublishIntercepted(string endpoint, string messageType)
    {
        var tags = new TagList
        {
            { "endpoint", endpoint },
            { "message_type", messageType }
        };

        _publishIntercepted.Add(1, tags);
    }

    internal void RecordDelayedRedelivery(string endpoint, string messageType, int level, string errorType)
    {
        if (!_redeliveryScheduled.Enabled)
        {
            return;
        }

        var tags = new TagList
        {
            { "endpoint", endpoint },
            { "message_type", messageType },
            { "level", BoxedLevel(level) },
            { "error_type", errorType }
        };

        _redeliveryScheduled.Add(1, tags);
    }

    internal void RecordDelayedRedeliveryExhausted(string endpoint, string messageType, string errorType)
    {
        if (!_redeliveryExhausted.Enabled)
        {
            return;
        }

        var tags = new TagList
        {
            { "endpoint", endpoint },
            { "message_type", messageType },
            { "error_type", errorType }
        };

        _redeliveryExhausted.Add(1, tags);
    }

    /// <remarks>
    /// <paramref name="reason"/> comes from the closed set of stage telemetry constants in the core and is
    /// passed through without normalization.
    /// </remarks>
    internal void RecordDelayedRedeliveryFailed(string endpoint, string reason)
    {
        if (!_redeliveryFailed.Enabled)
        {
            return;
        }

        var tags = new TagList
        {
            { "endpoint", endpoint },
            { "reason", reason }
        };

        _redeliveryFailed.Add(1, tags);
    }

    /// <remarks>
    /// <paramref name="reason"/> comes from the closed set of stage telemetry constants in the core and is
    /// passed through without normalization.
    /// </remarks>
    internal void RecordDelayedRedeliveryDeferred(string endpoint, string reason)
    {
        if (!_redeliveryDeferred.Enabled)
        {
            return;
        }

        var tags = new TagList
        {
            { "endpoint", endpoint },
            { "reason", reason }
        };

        _redeliveryDeferred.Add(1, tags);
    }

    public void Dispose() => _meter.Dispose();

    private static object BoxedLevel(int level) =>
        (uint)level < (uint)BoxedLevels.Length ? BoxedLevels[level] : level;

    private static object[] CreateBoxedLevels()
    {
        object[] levels = new object[MaxCachedLevel + 1];
        for (int i = 0; i < levels.Length; i++)
        {
            levels[i] = i;
        }

        return levels;
    }
}
