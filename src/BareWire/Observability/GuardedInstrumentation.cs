using System.Diagnostics;
using BareWire.Abstractions.Observability;
using Microsoft.Extensions.Logging;

namespace BareWire;

// Keeps an exception of the instrumentation (a MeterListener, an ActivityListener or a custom implementation) away from
// the component that records. Without it a failing listener left bytes in the publish budget for good, ended the
// publisher loop and reported messages that had been sent as failed.
// Failures are logged at most once a minute: a listener that fails once usually fails on every message.
// No lambdas: these methods run on every message and must not allocate.
internal sealed partial class GuardedInstrumentation(
    IBareWireInstrumentation inner, ILogger logger, TimeProvider? timeProvider = null)
    : IBareWireInstrumentation
{
    private static readonly TimeSpan s_reportInterval = TimeSpan.FromMinutes(1);

    private readonly TimeProvider _timeProvider = timeProvider ?? TimeProvider.System;
    private long _unreportedFailures;
    private long _lastReportTicks; // UTC ticks; 0 = never

    public Activity? StartPublishActivity(string messageType, string destination, Guid messageId)
    {
        try
        {
            return inner.StartPublishActivity(messageType, destination, messageId);
        }
        catch (Exception ex)
        {
            ReportFailure(nameof(StartPublishActivity), ex);
            return null;
        }
    }

    public Activity? StartConsumeActivity(
        string messageType,
        string endpoint,
        Guid messageId,
        IReadOnlyDictionary<string, string> headers)
    {
        try
        {
            return inner.StartConsumeActivity(messageType, endpoint, messageId, headers);
        }
        catch (Exception ex)
        {
            ReportFailure(nameof(StartConsumeActivity), ex);
            return null;
        }
    }

    public Activity? StartSagaTransitionActivity(
        string sagaType,
        string stateFrom,
        string stateTo,
        Guid correlationId)
    {
        try
        {
            return inner.StartSagaTransitionActivity(sagaType, stateFrom, stateTo, correlationId);
        }
        catch (Exception ex)
        {
            ReportFailure(nameof(StartSagaTransitionActivity), ex);
            return null;
        }
    }

    // Ends a span. Not part of the interface: Activity.Dispose calls the listeners directly.
    public void StopActivity(Activity? activity)
    {
        try
        {
            activity?.Dispose();
        }
        catch (Exception ex)
        {
            ReportFailure(nameof(StopActivity), ex);
        }
    }

    public void RecordPublish(string endpoint, string messageType, int messageSize)
    {
        try
        {
            inner.RecordPublish(endpoint, messageType, messageSize);
        }
        catch (Exception ex)
        {
            ReportFailure(nameof(RecordPublish), ex);
        }
    }

    public void RecordConsume(string endpoint, string messageType, double durationMs, int messageSize)
    {
        try
        {
            inner.RecordConsume(endpoint, messageType, durationMs, messageSize);
        }
        catch (Exception ex)
        {
            ReportFailure(nameof(RecordConsume), ex);
        }
    }

    public void RecordFailure(string endpoint, string messageType, string errorType)
    {
        try
        {
            inner.RecordFailure(endpoint, messageType, errorType);
        }
        catch (Exception ex)
        {
            ReportFailure(nameof(RecordFailure), ex);
        }
    }

    public void RecordRetryAttempt(string endpoint, string messageType, string errorType)
    {
        try
        {
            inner.RecordRetryAttempt(endpoint, messageType, errorType);
        }
        catch (Exception ex)
        {
            ReportFailure(nameof(RecordRetryAttempt), ex);
        }
    }

    public void RecordDeadLetter(string endpoint, string messageType)
    {
        try
        {
            inner.RecordDeadLetter(endpoint, messageType);
        }
        catch (Exception ex)
        {
            ReportFailure(nameof(RecordDeadLetter), ex);
        }
    }

    public void RecordInflight(string endpoint, string messageType, int delta, int bytesDelta)
    {
        try
        {
            inner.RecordInflight(endpoint, messageType, delta, bytesDelta);
        }
        catch (Exception ex)
        {
            ReportFailure(nameof(RecordInflight), ex);
        }
    }

    public void RecordPublishPending(string endpoint, int delta)
    {
        try
        {
            inner.RecordPublishPending(endpoint, delta);
        }
        catch (Exception ex)
        {
            ReportFailure(nameof(RecordPublishPending), ex);
        }
    }

    public void RecordPublishRejected(string endpoint, string messageType)
    {
        try
        {
            inner.RecordPublishRejected(endpoint, messageType);
        }
        catch (Exception ex)
        {
            ReportFailure(nameof(RecordPublishRejected), ex);
        }
    }

    public void RecordPublishIntercepted(string endpoint, string messageType)
    {
        try
        {
            inner.RecordPublishIntercepted(endpoint, messageType);
        }
        catch (Exception ex)
        {
            ReportFailure(nameof(RecordPublishIntercepted), ex);
        }
    }

    public void RecordDelayedRedelivery(string endpoint, string messageType, int level, string errorType)
    {
        try
        {
            inner.RecordDelayedRedelivery(endpoint, messageType, level, errorType);
        }
        catch (Exception ex)
        {
            ReportFailure(nameof(RecordDelayedRedelivery), ex);
        }
    }

    public void RecordDelayedRedeliveryExhausted(string endpoint, string messageType, string errorType)
    {
        try
        {
            inner.RecordDelayedRedeliveryExhausted(endpoint, messageType, errorType);
        }
        catch (Exception ex)
        {
            ReportFailure(nameof(RecordDelayedRedeliveryExhausted), ex);
        }
    }

    public void RecordDelayedRedeliveryFailed(string endpoint, string reason)
    {
        try
        {
            inner.RecordDelayedRedeliveryFailed(endpoint, reason);
        }
        catch (Exception ex)
        {
            ReportFailure(nameof(RecordDelayedRedeliveryFailed), ex);
        }
    }

    public void RecordDelayedRedeliveryDeferred(string endpoint, string reason)
    {
        try
        {
            inner.RecordDelayedRedeliveryDeferred(endpoint, reason);
        }
        catch (Exception ex)
        {
            ReportFailure(nameof(RecordDelayedRedeliveryDeferred), ex);
        }
    }

    public void InjectTraceContext(Activity? activity, IDictionary<string, string> headers)
    {
        try
        {
            inner.InjectTraceContext(activity, headers);
        }
        catch (Exception ex)
        {
            ReportFailure(nameof(InjectTraceContext), ex);
        }
    }

    public Activity? ExtractTraceContext(IReadOnlyDictionary<string, string> headers, string operationName)
    {
        try
        {
            return inner.ExtractTraceContext(headers, operationName);
        }
        catch (Exception ex)
        {
            ReportFailure(nameof(ExtractTraceContext), ex);
            return null;
        }
    }

    // Only the exception type is logged: its message may carry tag or header values.
    private void ReportFailure(string member, Exception exception)
    {
        Interlocked.Increment(ref _unreportedFailures);

        long last = Interlocked.Read(ref _lastReportTicks);
        long now = _timeProvider.GetUtcNow().Ticks;
        if (now - last < s_reportInterval.Ticks || Interlocked.CompareExchange(ref _lastReportTicks, now, last) != last)
            return;

        LogInstrumentationFailed(
            logger, member, exception.GetType().Name, Interlocked.Exchange(ref _unreportedFailures, 0));
    }

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Instrumentation failed in {Member} with {ExceptionType} ({FailureCount} failure(s) since the last "
            + "entry, logged at most once a minute); message processing continues without the lost measurements.")]
    private static partial void LogInstrumentationFailed(
        ILogger logger, string member, string exceptionType, long failureCount);
}
