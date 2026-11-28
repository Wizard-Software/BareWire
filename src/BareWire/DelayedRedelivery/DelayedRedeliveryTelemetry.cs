using System.Diagnostics;
using BareWire.Abstractions.Exceptions;
using Microsoft.Extensions.Logging;

namespace BareWire.DelayedRedelivery;

/// <summary>
/// Tracing helpers of <see cref="DelayedRedeliveryStage"/>: the <c>delayed_redelivery</c> span source, the guarded
/// start and stop of that span, and the closed sets of <c>reason</c> values reported to instrumentation. Nothing here
/// throws: a failing <see cref="ActivityListener"/> must never leave the settlement stage.
/// </summary>
internal static partial class DelayedRedeliveryTelemetry
{
    /// <summary>The source name, identical to the one <c>AddSource("BareWire")</c> subscribes to.</summary>
    internal const string SourceName = "BareWire";

    /// <summary>The operation name of the stage span.</summary>
    internal const string ActivityName = "delayed_redelivery";

    /// <summary>The span tag carrying the one-based redelivery level.</summary>
    internal const string LevelTag = "barewire.redelivery.level";

    /// <summary>The span tag carrying the configured endpoint name.</summary>
    internal const string DestinationTag = "messaging.destination";

    /// <summary>The reason reported when a message is deferred because its inbox claim is still active.</summary>
    internal const string DeferredReason = "inbox_claim_active";

    // Immutable, thread-safe BCL source (the same pattern as BareWireActivitySource); no mutable state.
    internal static readonly ActivitySource Source =
        new(SourceName, typeof(DelayedRedeliveryTelemetry).Assembly.GetName().Version?.ToString());

    // Boxed levels 0..MaxLevels, filled once by the static initializer and never written afterwards.
    private static readonly object[] BoxedLevels = CreateBoxedLevels();

    /// <summary>
    /// Starts the stage span when the source has listeners. Without listeners it allocates nothing and does not
    /// touch <see cref="Activity.Current"/>. With listeners <paramref name="previousCurrent"/> is always captured.
    /// </summary>
    /// <param name="endpointName">The configured endpoint name.</param>
    /// <param name="consumeActivity">The already stopped consume span, or <see langword="null"/>.</param>
    /// <param name="logger">The logger for a listener failure.</param>
    /// <param name="messageId">The message identifier for a listener failure log.</param>
    /// <param name="correlationId">The correlation identifier for a listener failure log.</param>
    /// <param name="previousCurrent"><see cref="Activity.Current"/> before the start (valid when <paramref name="captured"/>).</param>
    /// <param name="captured">Whether <paramref name="previousCurrent"/> must be restored by <see cref="TryStopStage"/>.</param>
    /// <returns>The started span, or <see langword="null"/> when nobody listens or a listener failed.</returns>
    internal static Activity? TryStartStage(
        string endpointName,
        Activity? consumeActivity,
        ILogger logger,
        Guid messageId,
        Guid? correlationId,
        out Activity? previousCurrent,
        out bool captured)
    {
        previousCurrent = null;
        captured = false;

        if (!Source.HasListeners())
        {
            return null;
        }

        Activity? previous = Activity.Current;
        previousCurrent = previous;
        captured = true;

        try
        {
            ActivityContext parent = default;
            ActivityLink[]? links = null;
            if (consumeActivity is not null)
            {
                parent = ParentOf(consumeActivity);
                links = [new ActivityLink(consumeActivity.Context)];
            }

            // A default parent would otherwise make the BCL adopt the ambient, unrelated Activity.Current.
            if (parent == default && previous is not null)
            {
                Activity.Current = null;
            }

            Activity? activity = Source.StartActivity(ActivityName, ActivityKind.Internal, parent, tags: null, links: links);
            activity?.SetTag(DestinationTag, endpointName);
            return activity;
        }
        catch (Exception ex)
        {
            // Explicit handling: the BCL makes the new span current before ActivityStarted runs, so a throwing
            // listener leaves an orphaned span as the current one. Restore it and report no span.
            if (!ReferenceEquals(Activity.Current, previous))
            {
                Activity.Current = previous;
            }

            LogInstrumentationFailed(logger, endpointName, messageId, correlationId, ex.GetType().Name);
            return null;
        }
    }

    /// <summary>Stops the stage span and restores <see cref="Activity.Current"/>; never throws.</summary>
    /// <param name="stageActivity">The span from <see cref="TryStartStage"/>, or <see langword="null"/>.</param>
    /// <param name="previousCurrent">The value captured by <see cref="TryStartStage"/>.</param>
    /// <param name="captured">The flag from <see cref="TryStartStage"/>.</param>
    /// <param name="logger">The logger for a listener failure.</param>
    /// <param name="endpointName">The configured endpoint name.</param>
    /// <param name="messageId">The message identifier for a listener failure log.</param>
    /// <param name="correlationId">The correlation identifier for a listener failure log.</param>
    internal static void TryStopStage(
        Activity? stageActivity,
        Activity? previousCurrent,
        bool captured,
        ILogger logger,
        string endpointName,
        Guid messageId,
        Guid? correlationId)
    {
        if (!captured)
        {
            return;
        }

        try
        {
            stageActivity?.Stop();
        }
        catch (Exception ex)
        {
            // Explicit handling: a listener failure never leaves the stage.
            LogInstrumentationFailed(logger, endpointName, messageId, correlationId, ex.GetType().Name);
        }
        finally
        {
            if (!ReferenceEquals(Activity.Current, previousCurrent))
            {
                Activity.Current = previousCurrent;
            }
        }
    }

    /// <summary>The parent context of a consume span (its own parent), or <c>default</c> when it was a root.</summary>
    /// <param name="consumeActivity">The consume span; its identifiers stay readable after <c>Stop()</c>.</param>
    /// <returns>The parent context.</returns>
    internal static ActivityContext ParentOf(Activity consumeActivity)
    {
        ArgumentNullException.ThrowIfNull(consumeActivity);

        return consumeActivity.ParentSpanId == default
            ? default
            : new ActivityContext(
                consumeActivity.TraceId,
                consumeActivity.ParentSpanId,
                consumeActivity.ActivityTraceFlags,
                consumeActivity.TraceStateString,
                consumeActivity.HasRemoteParent);
    }

    /// <summary>Returns the level as a boxed value; cached for <c>0..MaxLevels</c>, boxed on demand outside it.</summary>
    /// <param name="level">The level.</param>
    /// <returns>The boxed level.</returns>
    internal static object BoxedLevel(int level) =>
        (uint)level < (uint)BoxedLevels.Length ? BoxedLevels[level] : level;

    /// <summary>Maps a transport rejection reason onto the closed set <c>confirm_nack | returned | publish_error</c>.</summary>
    /// <param name="reason">The rejection reason of the transport.</param>
    /// <returns>The low-cardinality reason.</returns>
    internal static string MapRejection(string reason)
    {
        if (string.Equals(reason, "confirm_nack", StringComparison.Ordinal))
        {
            return "confirm_nack";
        }

        return reason.StartsWith("returned", StringComparison.Ordinal)
            ? "returned"
            : "publish_error";
    }

    /// <summary>Maps an ambiguous republish failure onto <c>timeout | channel_closed | publish_error</c>.</summary>
    /// <param name="exception">The failure.</param>
    /// <returns>The low-cardinality reason.</returns>
    internal static string MapAmbiguous(Exception exception) => exception switch
    {
        TimeoutException => "timeout",
        BareWireTransportException => "channel_closed",
        _ => "publish_error",
    };

    // MessageId and CorrelationId are mandatory in every log; exception type only, never the message text.
    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Delayed redelivery instrumentation failed ({ExceptionType}) for message {MessageId} (correlation {CorrelationId}) on endpoint {EndpointName}; the settlement continues.")]
    internal static partial void LogInstrumentationFailed(
        ILogger logger, string endpointName, Guid messageId, Guid? correlationId, string exceptionType);

    private static object[] CreateBoxedLevels()
    {
        object[] levels = new object[DelayedRedeliveryStartupValidator.MaxLevels + 1];
        for (int i = 0; i < levels.Length; i++)
        {
            levels[i] = i;
        }

        return levels;
    }
}
