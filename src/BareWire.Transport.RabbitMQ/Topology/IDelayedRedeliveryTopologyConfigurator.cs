namespace BareWire.Transport.RabbitMQ.Topology;

/// <summary>
/// Fluent configuration of a delayed-redelivery topology declared with
/// <see cref="RabbitMqDelayedRedeliveryTopologyExtensions.DeclareDelayedRedelivery(BareWire.Abstractions.Topology.ITopologyConfigurator, string, Action{IDelayedRedeliveryTopologyConfigurator})"/>.
/// </summary>
public interface IDelayedRedeliveryTopologyConfigurator
{
    /// <summary>
    /// Sets the redelivery intervals, one level per interval. Replaces any previously set intervals.
    /// </summary>
    /// <param name="intervals">Positive intervals of whole seconds, in level order.</param>
    /// <returns>This configurator, for chaining.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="intervals"/> is <see langword="null"/>.</exception>
    IDelayedRedeliveryTopologyConfigurator Intervals(params TimeSpan[] intervals);

    /// <summary>Selects the broker mechanism. Defaults to <see cref="RabbitMqDelayedRedeliveryStrategy.TtlDeadLetterCascade"/>.</summary>
    /// <param name="strategy">The strategy.</param>
    /// <returns>This configurator, for chaining.</returns>
    IDelayedRedeliveryTopologyConfigurator Strategy(RabbitMqDelayedRedeliveryStrategy strategy);

    /// <summary>Sets <c>x-max-length</c> on every level queue.</summary>
    /// <param name="messages">The maximum number of messages per level queue. Must be positive.</param>
    /// <returns>This configurator, for chaining.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="messages"/> is not positive.</exception>
    IDelayedRedeliveryTopologyConfigurator MaxLength(long messages);

    /// <summary>Sets <c>x-max-length-bytes</c> on every level queue.</summary>
    /// <param name="bytes">The maximum total body size per level queue, in bytes. Must be positive.</param>
    /// <returns>This configurator, for chaining.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="bytes"/> is not positive.</exception>
    IDelayedRedeliveryTopologyConfigurator MaxLengthBytes(long bytes);
}
