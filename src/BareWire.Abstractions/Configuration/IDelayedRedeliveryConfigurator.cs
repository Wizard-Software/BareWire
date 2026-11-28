namespace BareWire.Abstractions.Configuration;

/// <summary>
/// Configures delayed redelivery (second-level retry) for a receive endpoint or a single consumer:
/// after the in-process retry is exhausted, a failed message is redelivered later, after a longer
/// delay, instead of being dead-lettered immediately.
/// </summary>
/// <remarks>
/// <para>
/// Methods return the configurator so calls can be chained. There is no default schedule: intervals are
/// required, and a configuration with zero levels (no call to <see cref="Intervals"/>) is rejected with a
/// configuration error when the bus starts.
/// </para>
/// <para>
/// A failure caused by a serialization error or an unknown payload is never redelivered later. This is
/// decided by exception type: a <c>BareWireSerializationException</c> or <c>UnknownPayloadException</c>,
/// thrown directly or wrapped in another exception (through its inner exception or inside an aggregate
/// exception), is never eligible, wherever it originated (including consumer code), and no filter changes
/// that. The search for a wrapped exception is bounded to a nesting depth of 8 and 32 inspected exceptions;
/// beyond that limit the search stops and the failure is treated as not excluded (fail-open).
/// </para>
/// <para>
/// <see cref="OperationCanceledException"/> gets no special treatment from the filters; to keep it out of
/// delayed redelivery, call <c>Ignore&lt;OperationCanceledException&gt;()</c>.
/// </para>
/// </remarks>
public interface IDelayedRedeliveryConfigurator
{
    /// <summary>
    /// Sets the delays applied before each successive delayed redelivery. The number of intervals is the
    /// number of delayed redelivery levels. Between 1 and 20 intervals; each must be greater than zero and not
    /// exceed the transport's maximum delay. A configuration without intervals, with more than 20, or with an
    /// out-of-range interval is rejected with a configuration error when the bus starts. Packages may register
    /// additional constraints (a minimum interval per level and a maximum total span); a schedule that
    /// violates any of them is rejected at start as well.
    /// </summary>
    /// <param name="intervals">The delay before each redelivery level, in order. Must not be empty.</param>
    /// <returns>This configurator, for chaining.</returns>
    IDelayedRedeliveryConfigurator Intervals(params TimeSpan[] intervals);

    /// <summary>
    /// Restricts delayed redelivery to failures caused by <typeparamref name="TException"/> (or a type
    /// derived from it). The thrown exception is matched; its inner exceptions are not inspected. May be
    /// called more than once to accumulate exception types.
    /// </summary>
    /// <typeparam name="TException">The exception type that triggers delayed redelivery.</typeparam>
    /// <returns>This configurator, for chaining.</returns>
    IDelayedRedeliveryConfigurator Handle<TException>() where TException : Exception;

    /// <summary>
    /// Excludes failures caused by <typeparamref name="TException"/> (or a type derived from it) from
    /// delayed redelivery. The thrown exception is matched; its inner exceptions are not inspected. May be
    /// called more than once to accumulate exception types.
    /// </summary>
    /// <typeparam name="TException">The exception type that bypasses delayed redelivery.</typeparam>
    /// <returns>This configurator, for chaining.</returns>
    IDelayedRedeliveryConfigurator Ignore<TException>() where TException : Exception;

    /// <summary>
    /// Runs the full in-process retry sequence again on every delayed redelivery cycle, instead of a
    /// single attempt per cycle.
    /// </summary>
    /// <returns>This configurator, for chaining.</returns>
    IDelayedRedeliveryConfigurator FullRetryEachCycle();
}
