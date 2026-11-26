namespace BareWire.Abstractions.Configuration;

/// <summary>
/// Configures delayed redelivery (second-level retry) for a receive endpoint or a single consumer:
/// after the in-process retry is exhausted, a failed message is redelivered later, after a longer
/// delay, instead of being dead-lettered immediately.
/// </summary>
/// <remarks>
/// Methods return the configurator so calls can be chained. Not calling <see cref="Intervals"/> leaves
/// the interval schedule at its default.
/// </remarks>
public interface IDelayedRedeliveryConfigurator
{
    /// <summary>
    /// Sets the delays applied before each successive delayed redelivery. The number of intervals is the
    /// number of delayed redelivery levels.
    /// </summary>
    /// <param name="intervals">The delay before each redelivery level, in order. Must not be empty.</param>
    /// <returns>This configurator, for chaining.</returns>
    IDelayedRedeliveryConfigurator Intervals(params TimeSpan[] intervals);

    /// <summary>
    /// Restricts delayed redelivery to failures caused by <typeparamref name="TException"/> (or a type
    /// derived from it). May be called more than once to accumulate exception types.
    /// </summary>
    /// <typeparam name="TException">The exception type that triggers delayed redelivery.</typeparam>
    /// <returns>This configurator, for chaining.</returns>
    IDelayedRedeliveryConfigurator Handle<TException>() where TException : Exception;

    /// <summary>
    /// Excludes failures caused by <typeparamref name="TException"/> (or a type derived from it) from
    /// delayed redelivery. May be called more than once to accumulate exception types.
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
