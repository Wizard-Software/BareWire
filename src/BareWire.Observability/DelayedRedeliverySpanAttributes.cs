using System.Diagnostics;

namespace BareWire.Observability;

/// <summary>
/// Sets outcome attributes on the <c>delayed_redelivery</c> span started by the delayed redelivery stage.
/// </summary>
internal static class DelayedRedeliverySpanAttributes
{
    internal const string SourceName = "BareWire";
    internal const string ActivityName = "delayed_redelivery";
    internal const string OutcomeTag = "barewire.redelivery.outcome";
    internal const string ReasonTag = "barewire.redelivery.reason";
    internal const string ErrorTypeTag = "error.type";
    internal const string Scheduled = "scheduled";
    internal const string Exhausted = "exhausted";
    internal const string Failed = "failed";
    internal const string Deferred = "deferred";

    /// <summary>
    /// Tags <see cref="Activity.Current"/> with the redelivery outcome when it is the delayed redelivery stage span.
    /// </summary>
    /// <param name="outcome">The outcome (<c>scheduled</c>, <c>exhausted</c>, <c>failed</c> or <c>deferred</c>).</param>
    /// <param name="reason">The low-cardinality reason, or <see langword="null"/> when not applicable.</param>
    /// <param name="errorType">The error type name, or <see langword="null"/> when not applicable.</param>
    /// <remarks>
    /// The span is recognised by source name, operation name and <see cref="ActivityKind.Internal"/>. Renaming the
    /// span in the core without updating these constants silently disables the attributes (accepted risk).
    /// Without a current activity this is a single null comparison and allocates nothing.
    /// </remarks>
    internal static void Annotate(string outcome, string? reason, string? errorType)
    {
        Activity? activity = Activity.Current;

        if (activity is null
            || !activity.IsAllDataRequested
            || activity.Kind != ActivityKind.Internal
            || activity.OperationName != ActivityName
            || activity.Source.Name != SourceName)
        {
            return;
        }

        activity.SetTag(OutcomeTag, outcome);

        if (reason is not null)
        {
            activity.SetTag(ReasonTag, reason);
        }

        if (errorType is not null)
        {
            activity.SetTag(ErrorTypeTag, errorType);
        }
    }
}
