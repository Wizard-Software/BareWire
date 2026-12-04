using System.Diagnostics;
using BareWire.Abstractions.Observability;

namespace BareWire.Observability;

internal sealed class BareWireInstrumentation(BareWireMetrics metrics)
    : IBareWireInstrumentation, IDisposable
{
    public Activity? StartPublishActivity(string messageType, string destination, Guid messageId)
        => BareWireActivitySource.Source.HasListeners()
            ? BareWireActivitySource.StartPublish(messageType, destination, messageId)
            : null; // avoids building the span name string when nobody listens

    public Activity? StartConsumeActivity(
        string messageType,
        string endpoint,
        Guid messageId,
        IReadOnlyDictionary<string, string> headers)
    {
        ActivityContext parentContext = TraceContextPropagator.ExtractParentContext(headers);

        return BareWireActivitySource.StartConsume(messageType, endpoint, messageId, parentContext);
    }

    public Activity? StartSagaTransitionActivity(
        string sagaType,
        string stateFrom,
        string stateTo,
        Guid correlationId)
        => BareWireActivitySource.StartSagaTransition(sagaType, stateFrom, stateTo, correlationId);

    public void RecordPublish(string endpoint, string messageType, int messageSize)
        => metrics.RecordPublish(endpoint, messageType, messageSize);

    public void RecordConsume(string endpoint, string messageType, double durationMs, int messageSize)
        => metrics.RecordConsume(endpoint, messageType, durationMs, messageSize);

    public void RecordFailure(string endpoint, string messageType, string errorType)
        => metrics.RecordFailure(endpoint, messageType, errorType);

    public void RecordRetryAttempt(string endpoint, string messageType, string errorType)
        => metrics.RecordRetryAttempt(endpoint, messageType, errorType);

    public void RecordDeadLetter(string endpoint, string messageType)
        => metrics.RecordDeadLetter(endpoint, messageType);

    public void RecordInflight(string endpoint, string messageType, int delta, int bytesDelta)
        => metrics.RecordInflight(endpoint, messageType, delta, bytesDelta);

    public void RecordPublishPending(string endpoint, int delta)
        => metrics.RecordPublishPending(endpoint, delta);

    public void RecordPublishRejected(string endpoint, string messageType)
        => metrics.RecordPublishRejected(endpoint, messageType);

    public void RecordPublishIntercepted(string endpoint, string messageType)
        => metrics.RecordPublishIntercepted(endpoint, messageType);

    public void RecordDelayedRedelivery(string endpoint, string messageType, int level, string errorType)
    {
        metrics.RecordDelayedRedelivery(endpoint, messageType, level, errorType);
        DelayedRedeliverySpanAttributes.Annotate(DelayedRedeliverySpanAttributes.Scheduled, reason: null, errorType);
    }

    public void RecordDelayedRedeliveryExhausted(string endpoint, string messageType, string errorType)
    {
        metrics.RecordDelayedRedeliveryExhausted(endpoint, messageType, errorType);
        DelayedRedeliverySpanAttributes.Annotate(DelayedRedeliverySpanAttributes.Exhausted, reason: null, errorType);
    }

    public void RecordDelayedRedeliveryFailed(string endpoint, string reason)
    {
        metrics.RecordDelayedRedeliveryFailed(endpoint, reason);
        DelayedRedeliverySpanAttributes.Annotate(DelayedRedeliverySpanAttributes.Failed, reason, errorType: null);
    }

    public void RecordDelayedRedeliveryDeferred(string endpoint, string reason)
    {
        metrics.RecordDelayedRedeliveryDeferred(endpoint, reason);
        DelayedRedeliverySpanAttributes.Annotate(DelayedRedeliverySpanAttributes.Deferred, reason, errorType: null);
    }

    public void InjectTraceContext(Activity? activity, IDictionary<string, string> headers)
        => TraceContextPropagator.InjectTraceContext(activity, headers);

    public Activity? ExtractTraceContext(IReadOnlyDictionary<string, string> headers, string operationName)
        => TraceContextPropagator.ExtractTraceContext(headers, operationName);

    public void Dispose() => metrics.Dispose();
}
