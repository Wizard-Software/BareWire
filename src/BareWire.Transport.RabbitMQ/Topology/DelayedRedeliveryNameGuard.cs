using BareWire.Abstractions.Exceptions;
using BareWire.Abstractions.Topology;
using BareWire.Transport.RabbitMQ.Configuration;
using BareWire.Transport.RabbitMQ.Internal;

namespace BareWire.Transport.RabbitMQ.Topology;

/// <summary>
/// Keeps the delayed-redelivery level queue names private to the transport: only the transport declares and
/// publishes to a level queue, so no receive endpoint, queue declaration, exchange binding or dead-letter route may
/// reuse a level queue name. Names are compared ordinally.
/// </summary>
/// <remarks>
/// Rules 3 and 4 are defence in depth against a configuration mistake. They do not protect against a forged header:
/// the default exchange still reaches every queue.
/// </remarks>
internal static class DelayedRedeliveryNameGuard
{
    private const string DeadLetterExchangeKey = "x-dead-letter-exchange";
    private const string DeadLetterRoutingKeyKey = "x-dead-letter-routing-key";

    /// <summary>Validates all four rules; throws on the first violation.</summary>
    /// <param name="endpoints">The receive endpoints of the configuration.</param>
    /// <param name="topology">The merged topology, or <see langword="null"/> when none was configured.</param>
    /// <param name="declarations">The delayed-redelivery declarations.</param>
    /// <exception cref="BareWireConfigurationException">A rule is violated.</exception>
    internal static void Validate(
        IReadOnlyList<RabbitMqEndpointConfiguration> endpoints,
        TopologyDeclaration? topology,
        IReadOnlyList<DelayedRedeliveryDeclaration> declarations)
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        ArgumentNullException.ThrowIfNull(declarations);

        HashSet<string> levelNames = CollectLevelQueueNames(declarations);

        // Rule 1: an endpoint must not consume a level queue.
        foreach (RabbitMqEndpointConfiguration endpoint in endpoints)
        {
            if (levelNames.Contains(endpoint.QueueName))
            {
                throw new BareWireConfigurationException(
                    "ReceiveEndpoint", endpoint.QueueName,
                    "a receive endpoint name that is not a delayed-redelivery level queue name");
            }
        }

        // Rule 2: the infix is reserved, whether or not a declaration exists.
        foreach (RabbitMqEndpointConfiguration endpoint in endpoints)
        {
            if (endpoint.QueueName.Contains(DelayedRedeliveryQueueName.Infix, StringComparison.Ordinal))
            {
                throw new BareWireConfigurationException(
                    "ReceiveEndpoint", endpoint.QueueName,
                    $"a receive endpoint name that does not contain '{DelayedRedeliveryQueueName.Infix}'");
            }
        }

        ValidateTopology(topology, declarations);
    }

    /// <summary>
    /// Validates rules 3 and 4 on a topology: every level queue is declared at most once and exactly as the
    /// declaration requires, no exchange binding targets a level queue, and no other queue dead-letters into one
    /// through the default exchange. Runs once when the configuration is built and again on the topology the bus
    /// deploys, so a topology registered outside the configurator is checked too.
    /// </summary>
    /// <param name="topology">The topology, or <see langword="null"/> when there is none.</param>
    /// <param name="declarations">The delayed-redelivery declarations.</param>
    /// <exception cref="BareWireConfigurationException">A rule is violated.</exception>
    internal static void ValidateTopology(
        TopologyDeclaration? topology,
        IReadOnlyList<DelayedRedeliveryDeclaration> declarations)
    {
        ArgumentNullException.ThrowIfNull(declarations);

        if (topology is null)
        {
            return;
        }

        Dictionary<string, QueueDeclaration> expected = CollectExpectedLevelQueues(declarations);
        if (expected.Count == 0)
        {
            return;
        }

        // Rule 3: a level queue is declared once, and exactly as DeclareDelayedRedelivery declares it. The check
        // never puts argument values in the message.
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (QueueDeclaration queue in topology.Queues)
        {
            if (!expected.TryGetValue(queue.Name, out QueueDeclaration? wanted))
            {
                continue;
            }

            if (!seen.Add(queue.Name))
            {
                throw new BareWireConfigurationException(
                    "ConfigureTopology.DeclareQueue", queue.Name,
                    "a queue name that is not a delayed-redelivery level queue name declared by DeclareDelayedRedelivery");
            }

            if (!MatchesExpected(queue, wanted))
            {
                throw new BareWireConfigurationException(
                    "ConfigureTopology.DeclareQueue", queue.Name,
                    "a level queue declaration equal to the one declared by DeclareDelayedRedelivery " +
                    "(same flags and arguments)");
            }
        }

        // Rule 4: no exchange binding to a level queue.
        foreach (ExchangeQueueBinding binding in topology.ExchangeQueueBindings)
        {
            if (expected.ContainsKey(binding.QueueName))
            {
                throw new BareWireConfigurationException(
                    "ConfigureTopology.BindExchangeToQueue",
                    $"{binding.ExchangeName} -> {binding.QueueName}",
                    "no exchange binding to a delayed-redelivery level queue (only the transport publishes to a level queue)");
            }
        }

        // Rule 4, dead-letter form: a queue that dead-letters through the default exchange to a level queue name
        // feeds the level queue without the transport. The level queues' own dead-letter route (back to the
        // endpoint queue) is checked by the equality rule above and is skipped here.
        foreach (QueueDeclaration queue in topology.Queues)
        {
            if (expected.ContainsKey(queue.Name) || queue.Arguments is null)
            {
                continue;
            }

            if (queue.Arguments.TryGetValue(DeadLetterExchangeKey, out object? exchange)
                && exchange is string { Length: 0 }
                && queue.Arguments.TryGetValue(DeadLetterRoutingKeyKey, out object? routingKey)
                && routingKey is string target
                && expected.ContainsKey(target))
            {
                throw new BareWireConfigurationException(
                    "ConfigureTopology.DeclareQueue.x-dead-letter-routing-key", queue.Name,
                    "a dead-letter route that does not target a delayed-redelivery level queue");
            }
        }
    }

    private static HashSet<string> CollectLevelQueueNames(IReadOnlyList<DelayedRedeliveryDeclaration> declarations)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (DelayedRedeliveryDeclaration declaration in declarations)
        {
            foreach (string name in declaration.LevelQueueNames)
            {
                names.Add(name);
            }
        }

        return names;
    }

    private static Dictionary<string, QueueDeclaration> CollectExpectedLevelQueues(
        IReadOnlyList<DelayedRedeliveryDeclaration> declarations)
    {
        var expected = new Dictionary<string, QueueDeclaration>(StringComparer.Ordinal);
        foreach (DelayedRedeliveryDeclaration declaration in declarations)
        {
            for (int i = 0; i < declaration.LevelQueueNames.Count; i++)
            {
                expected[declaration.LevelQueueNames[i]] = new QueueDeclaration(
                    declaration.LevelQueueNames[i],
                    Durable: true,
                    Exclusive: false,
                    AutoDelete: false,
                    DelayedRedeliveryTopology.BuildLevelQueueArguments(
                        declaration.EndpointQueue, declaration.Intervals[i], declaration.MaxLength, declaration.MaxLengthBytes));
            }
        }

        return expected;
    }

    private static bool MatchesExpected(QueueDeclaration actual, QueueDeclaration wanted)
    {
        if (actual.Durable != wanted.Durable
            || actual.Exclusive != wanted.Exclusive
            || actual.AutoDelete != wanted.AutoDelete
            || actual.Arguments is null
            || wanted.Arguments is null
            || actual.Arguments.Count != wanted.Arguments.Count)
        {
            return false;
        }

        foreach (KeyValuePair<string, object> pair in wanted.Arguments)
        {
            if (!actual.Arguments.TryGetValue(pair.Key, out object? value) || !ArgumentValuesEqual(pair.Value, value))
            {
                return false;
            }
        }

        return true;
    }

    // Integral values compare by value whatever their CLR width (an int 60000 and a long 60000 declare the same
    // argument on the broker); everything else compares with Equals.
    private static bool ArgumentValuesEqual(object expected, object? actual)
    {
        if (actual is null)
        {
            return false;
        }

        if (TryGetInt64(expected, out long left) && TryGetInt64(actual, out long right))
        {
            return left == right;
        }

        return expected.Equals(actual);
    }

    private static bool TryGetInt64(object value, out long result)
    {
        switch (value)
        {
            case sbyte v: result = v; return true;
            case byte v: result = v; return true;
            case short v: result = v; return true;
            case ushort v: result = v; return true;
            case int v: result = v; return true;
            case uint v: result = v; return true;
            case long v: result = v; return true;
            default: result = 0; return false;
        }
    }
}
