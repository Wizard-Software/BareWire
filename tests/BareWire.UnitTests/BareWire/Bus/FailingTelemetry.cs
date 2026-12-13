using System.Diagnostics;
using BareWire.Abstractions.Observability;
using Microsoft.Extensions.Logging;

namespace BareWire.UnitTests.Core.Bus;

/// <summary>Throws from the member named by <c>failOn</c>, or from every member for <c>All</c>.</summary>
internal sealed class FailingInstrumentation(string failOn) : IBareWireInstrumentation
{
    private static readonly ActivitySource s_source = CreateSourceWithFailingListener();

    // The listener fails when a span ends, that is inside Activity.Dispose.
    private static ActivitySource CreateSourceWithFailingListener()
    {
        ActivitySource source = new($"{nameof(FailingInstrumentation)}.{Guid.NewGuid()}");
        ActivitySource.AddActivityListener(new ActivityListener
        {
            ShouldListenTo = candidate => ReferenceEquals(candidate, source),
            Sample = static (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
            ActivityStopped = static _ => throw new InvalidOperationException("listener failed on stop"),
        });
        return source;
    }

    private void Call(string member)
    {
        if (failOn == "All" || failOn == member)
            throw new InvalidOperationException($"listener failed on {member}");
    }

    public void RecordPublishPending(string endpoint, int delta) => Call(delta > 0 ? "Pending+1" : "Pending-1");

    public void RecordPublish(string endpoint, string messageType, int messageSize) => Call("Published");

    public void RecordPublishRejected(string endpoint, string messageType) => Call("Rejected");

    public Activity? StartPublishActivity(string messageType, string destination, Guid messageId)
    {
        Call("StartActivity");
        return failOn is "InjectContext" or "StopActivity" ? s_source.StartActivity("publish") : null;
    }

    public Activity? StartConsumeActivity(
        string messageType, string endpoint, Guid messageId, IReadOnlyDictionary<string, string> headers)
    {
        Call("StartConsumeActivity");
        return failOn == "StopActivity" ? s_source.StartActivity("consume") : null;
    }

    public Activity? StartSagaTransitionActivity(
        string sagaType, string stateFrom, string stateTo, Guid correlationId) => null;

    public Activity? ExtractTraceContext(
        IReadOnlyDictionary<string, string> headers, string operationName) => null;

    public void InjectTraceContext(Activity? activity, IDictionary<string, string> headers)
        => Call("InjectContext");

    public void RecordConsume(string endpoint, string messageType, double durationMs, int messageSize)
        => Call("Consumed");

    public void RecordFailure(string endpoint, string messageType, string errorType) => Call("Failed");

    public void RecordRetryAttempt(string endpoint, string messageType, string errorType) => Call("Retried");

    public void RecordDeadLetter(string endpoint, string messageType) { }

    public void RecordInflight(string endpoint, string messageType, int delta, int bytesDelta) { }
}

// Like Microsoft.Extensions.Logging, which rethrows what a provider throws.
internal sealed class ThrowingLogger<T> : ILogger<T>
{
    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(
        LogLevel logLevel, EventId eventId, TState state, Exception? exception,
        Func<TState, Exception?, string> formatter)
        => throw new AggregateException("provider failed");
}
