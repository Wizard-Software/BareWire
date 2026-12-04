using System.ComponentModel;

namespace BareWire.Abstractions.Transport;

/// <summary>
/// Describes the limits a transport places on the intervals of delayed redelivery, so that an interval
/// schedule can be validated against the transport before the bus starts.
/// </summary>
/// <remarks>
/// This is an advanced extension point for transport authors; application code does not use it.
/// </remarks>
[EditorBrowsable(EditorBrowsableState.Advanced)]
public interface IDelayedRedeliveryIntervalConstraint
{
    /// <summary>
    /// Gets the shortest interval the transport can honour between two deliveries.
    /// </summary>
    TimeSpan MinimumInterval { get; }

    /// <summary>
    /// Gets the longest total span the transport can cover across all redelivery levels,
    /// or <see langword="null"/> when the transport imposes no overall limit.
    /// </summary>
    TimeSpan? MaximumSpan { get; }

    /// <summary>
    /// Gets a short human-readable name of the transport setting that causes these limits, used in
    /// validation messages.
    /// </summary>
    string Source { get; }
}
