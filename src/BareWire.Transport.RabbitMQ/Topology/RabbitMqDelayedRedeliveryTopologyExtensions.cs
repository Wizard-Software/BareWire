using BareWire.Abstractions.Exceptions;
using BareWire.Abstractions.Topology;

namespace BareWire.Transport.RabbitMQ.Topology;

/// <summary>
/// Explicit declaration of the delayed-redelivery level queues for an endpoint queue.
/// Nothing is declared unless one of these methods is called.
/// </summary>
/// <remarks>
/// With the default <see cref="RabbitMqDelayedRedeliveryStrategy.TtlDeadLetterCascade"/> strategy, one quorum queue
/// named <c>{endpointQueue}.delayed-redelivery.{interval}</c> is declared per interval. The level queues must not
/// be consumed: messages leave them through the TTL and dead-lettering back to the endpoint queue. The endpoint
/// queue itself is not declared by these methods.
/// </remarks>
public static class RabbitMqDelayedRedeliveryTopologyExtensions
{
    /// <summary>
    /// Declares one TTL + dead-letter level queue per interval for <paramref name="endpointQueue"/>.
    /// </summary>
    /// <param name="topology">The RabbitMQ topology configurator.</param>
    /// <param name="endpointQueue">The endpoint queue that redelivered messages return to.</param>
    /// <param name="intervals">One to 20 positive intervals of whole seconds, in level order. With the TTL plus
    /// dead-letter cascade they must format to distinct level queue names.</param>
    /// <exception cref="ArgumentNullException">An argument is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException"><paramref name="endpointQueue"/> is empty or whitespace.</exception>
    /// <exception cref="BareWireConfigurationException">
    /// The declaration is invalid, collides with an existing queue or endpoint declaration, or
    /// <paramref name="topology"/> is not a RabbitMQ topology configurator. Nothing is declared in that case.
    /// </exception>
    public static void DeclareDelayedRedelivery(
        this ITopologyConfigurator topology, string endpointQueue, params TimeSpan[] intervals) =>
        DeclareDelayedRedelivery(
            topology, endpointQueue, RabbitMqDelayedRedeliveryStrategy.TtlDeadLetterCascade, intervals);

    /// <summary>
    /// Declares delayed redelivery for <paramref name="endpointQueue"/> using the given strategy.
    /// </summary>
    /// <param name="topology">The RabbitMQ topology configurator.</param>
    /// <param name="endpointQueue">The endpoint queue that redelivered messages return to.</param>
    /// <param name="strategy">The broker mechanism.</param>
    /// <param name="intervals">One to 20 positive intervals of whole seconds, in level order. With the TTL plus
    /// dead-letter cascade they must format to distinct level queue names.</param>
    /// <exception cref="ArgumentNullException">An argument is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException"><paramref name="endpointQueue"/> is empty or whitespace.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="strategy"/> is not a defined value.</exception>
    /// <exception cref="BareWireConfigurationException">
    /// The declaration is invalid, collides with an existing queue or endpoint declaration, or
    /// <paramref name="topology"/> is not a RabbitMQ topology configurator. Nothing is declared in that case.
    /// </exception>
    public static void DeclareDelayedRedelivery(
        this ITopologyConfigurator topology,
        string endpointQueue,
        RabbitMqDelayedRedeliveryStrategy strategy,
        params TimeSpan[] intervals)
    {
        ArgumentNullException.ThrowIfNull(topology);
        ArgumentException.ThrowIfNullOrWhiteSpace(endpointQueue);
        ArgumentNullException.ThrowIfNull(intervals);

        DeclareCore(
            RequireRabbitMq(topology),
            DelayedRedeliveryTopology.CreateDeclaration(endpointQueue, strategy, intervals, maxLength: null, maxLengthBytes: null));
    }

    /// <summary>
    /// Declares delayed redelivery for <paramref name="endpointQueue"/> using a fluent configuration.
    /// </summary>
    /// <param name="topology">The RabbitMQ topology configurator.</param>
    /// <param name="endpointQueue">The endpoint queue that redelivered messages return to.</param>
    /// <param name="configure">Configures intervals, strategy and optional level queue limits.</param>
    /// <exception cref="ArgumentNullException">An argument is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException"><paramref name="endpointQueue"/> is empty or whitespace.</exception>
    /// <exception cref="BareWireConfigurationException">
    /// The declaration is invalid, collides with an existing queue or endpoint declaration, or
    /// <paramref name="topology"/> is not a RabbitMQ topology configurator. Nothing is declared in that case.
    /// </exception>
    public static void DeclareDelayedRedelivery(
        this ITopologyConfigurator topology,
        string endpointQueue,
        Action<IDelayedRedeliveryTopologyConfigurator> configure)
    {
        ArgumentNullException.ThrowIfNull(topology);
        ArgumentException.ThrowIfNullOrWhiteSpace(endpointQueue);
        ArgumentNullException.ThrowIfNull(configure);

        RabbitMqTopologyConfigurator rabbitMq = RequireRabbitMq(topology);
        var configurator = new DelayedRedeliveryTopologyConfigurator();
        configure(configurator);

        DeclareCore(rabbitMq, configurator.Build(endpointQueue));
    }

    private static RabbitMqTopologyConfigurator RequireRabbitMq(ITopologyConfigurator topology) =>
        topology as RabbitMqTopologyConfigurator
        ?? throw new BareWireConfigurationException(
            "DeclareDelayedRedelivery",
            topology.GetType().FullName,
            "the topology configurator of the RabbitMQ transport");

    private static void DeclareCore(RabbitMqTopologyConfigurator topology, DelayedRedeliveryDeclaration declaration)
    {
        foreach (string levelQueueName in declaration.LevelQueueNames)
        {
            if (topology.HasQueue(levelQueueName))
            {
                throw new BareWireConfigurationException(
                    "DeclareDelayedRedelivery.EndpointQueue", levelQueueName,
                    "a level queue name that is not already declared with DeclareQueue");
            }
        }

        topology.AddDelayedRedelivery(declaration);
        DelayedRedeliveryTopology.Declare(topology, declaration);
    }
}
