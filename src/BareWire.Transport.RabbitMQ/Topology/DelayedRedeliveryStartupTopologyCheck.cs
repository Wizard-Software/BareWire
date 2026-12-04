using System.Diagnostics;
using System.Globalization;
using BareWire.Abstractions.Exceptions;
using BareWire.Abstractions.Topology;
using BareWire.Abstractions.Transport;

namespace BareWire.Transport.RabbitMQ.Topology;

/// <summary>A condition worth a startup warning that does not stop the bus.</summary>
/// <param name="EndpointQueue">The endpoint queue the warning is about.</param>
/// <param name="Kind">What was found.</param>
internal sealed record DelayedRedeliveryStartupWarning(string EndpointQueue, DelayedRedeliveryStartupWarningKind Kind);

/// <summary>The kinds of startup warning.</summary>
internal enum DelayedRedeliveryStartupWarningKind
{
    /// <summary>The declared source queue is a classic queue; a cascade copy does not survive a node loss.</summary>
    ClassicSourceQueue,

    /// <summary>The declared quorum source queue has no dead-letter exchange for messages over the delivery limit.</summary>
    QuorumSourceQueueWithoutDeadLetterExchange,

    /// <summary>The level queues have neither a length nor a byte limit.</summary>
    LevelQueuesWithoutLengthLimit,
}

/// <summary>What the transport still has to do after the pure startup check.</summary>
/// <param name="QueuesToCheckPassively">Level queues the bus will not deploy, in declaration order, without duplicates.</param>
/// <param name="RequiresNativeDeliveryTimeBroker">Whether a starting endpoint uses the native delivery-time strategy.</param>
/// <param name="Warnings">The warnings to log.</param>
internal sealed record DelayedRedeliveryStartupPlan(
    IReadOnlyList<string> QueuesToCheckPassively,
    bool RequiresNativeDeliveryTimeBroker,
    IReadOnlyList<DelayedRedeliveryStartupWarning> Warnings);

/// <summary>
/// The startup checks of the delayed-redelivery topology that need no broker: the endpoints that start have a
/// declaration whose intervals equal the configured schedule, the source queue can hold a redelivered copy, and the
/// level queues are the ones the declaration asks for.
/// </summary>
/// <remarks>
/// The check never reads argument values into a message. The broker version check and the passive declare of the
/// listed queues run in the transport adapter; a later strategy check reuses <c>RabbitMqBrokerVersion</c> and that
/// adapter step instead of adding its own.
/// </remarks>
internal static class DelayedRedeliveryStartupTopologyCheck
{
    /// <summary>The first broker version that supports <c>x-opt-delivery-time</c>.</summary>
    internal static readonly Version NativeDeliveryTimeMinimumBrokerVersion = new(4, 4);

    private const string QueueTypeKey = "x-queue-type";
    private const string OverflowKey = "x-overflow";
    private const string MaxLengthKey = "x-max-length";
    private const string MaxLengthBytesKey = "x-max-length-bytes";
    private const string DeadLetterExchangeKey = "x-dead-letter-exchange";

    private enum SourceQueueType
    {
        Classic,
        Quorum,
        Other,
    }

    /// <summary>
    /// Evaluates the start requirements; performs no I/O.
    /// </summary>
    /// <param name="context">The start context the bus built.</param>
    /// <param name="declarations">The delayed-redelivery declarations of the configuration.</param>
    /// <returns>The plan the transport carries out against the broker.</returns>
    /// <exception cref="BareWireConfigurationException">The configuration cannot work at runtime.</exception>
    internal static DelayedRedeliveryStartupPlan Evaluate(
        TransportStartContext context, IReadOnlyList<DelayedRedeliveryDeclaration> declarations)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(declarations);

        // The topology the bus deploys may have been registered outside the configurator, so the name guard's
        // topology rules run again on exactly that object, before any connection exists.
        DelayedRedeliveryNameGuard.ValidateTopology(context.Topology, declarations);

        HashSet<string> busQueues = new(StringComparer.Ordinal);
        if (context.Topology is not null)
        {
            foreach (QueueDeclaration queue in context.Topology.Queues)
            {
                busQueues.Add(queue.Name);
            }
        }

        List<string> passive = [];
        HashSet<string> passiveSeen = new(StringComparer.Ordinal);
        List<DelayedRedeliveryStartupWarning> warnings = [];
        bool requiresNative = false;

        foreach (string endpoint in context.DelayedRedeliveryEndpoints)
        {
            DelayedRedeliveryDeclaration declaration = FindDeclaration(endpoint, declarations);
            CheckSchedule(endpoint, declaration, context.DelayedRedeliverySchedules);

            QueueDeclaration? source = FindSourceQueue(endpoint, context.Topology);
            bool native = IsNative(declaration);
            requiresNative |= native;

            if (source is not null)
            {
                CheckSourceQueue(endpoint, source, native, warnings);
            }

            if (!native && declaration.MaxLength is null && declaration.MaxLengthBytes is null)
            {
                warnings.Add(new DelayedRedeliveryStartupWarning(
                    endpoint, DelayedRedeliveryStartupWarningKind.LevelQueuesWithoutLengthLimit));
            }

            // Only the declaration of this starting endpoint contributes level queues to the passive list.
            Debug.Assert(
                string.Equals(declaration.EndpointQueue, endpoint, StringComparison.Ordinal),
                "A level queue to check must belong to a starting endpoint's own declaration.");
            foreach (string levelQueue in declaration.LevelQueueNames)
            {
                if (!busQueues.Contains(levelQueue) && passiveSeen.Add(levelQueue))
                {
                    passive.Add(levelQueue);
                }
            }
        }

        return new DelayedRedeliveryStartupPlan(passive, requiresNative, warnings);
    }

    private static DelayedRedeliveryDeclaration FindDeclaration(
        string endpoint, IReadOnlyList<DelayedRedeliveryDeclaration> declarations)
    {
        foreach (DelayedRedeliveryDeclaration declaration in declarations)
        {
            if (string.Equals(declaration.EndpointQueue, endpoint, StringComparison.Ordinal))
            {
                return declaration;
            }
        }

        // E1: the bus runs the endpoint with delayed redelivery, but no DeclareDelayedRedelivery names its queue.
        throw new BareWireConfigurationException(
            $"{endpoint}.DelayedRedelivery", endpoint,
            "a DeclareDelayedRedelivery(...) declaration for the endpoint queue in ConfigureTopology");
    }

    private static void CheckSchedule(
        string endpoint,
        DelayedRedeliveryDeclaration declaration,
        IReadOnlyDictionary<string, IReadOnlyList<TimeSpan>>? schedules)
    {
        IReadOnlyList<TimeSpan>? schedule = null;
        if (schedules is not null && schedules.TryGetValue(endpoint, out IReadOnlyList<TimeSpan>? found))
        {
            schedule = found;
        }

        if (schedule is not null && SameIntervals(schedule, declaration.Intervals))
        {
            return;
        }

        // E2. The option name differs from the core check on purpose, so the two failures stay distinguishable.
        throw new BareWireConfigurationException(
            $"{endpoint}.DelayedRedelivery.Intervals.Declaration",
            schedule is null ? null : FormatIntervals(schedule),
            "the intervals declared by DeclareDelayedRedelivery: " + FormatIntervals(declaration.Intervals));
    }

    private static void CheckSourceQueue(
        string endpoint, QueueDeclaration source, bool native, List<DelayedRedeliveryStartupWarning> warnings)
    {
        string? overflow = source.Arguments is not null
            && source.Arguments.TryGetValue(OverflowKey, out object? overflowValue)
            && overflowValue is string overflowText
                ? overflowText
                : null;

        // E3: a full source queue would silently drop the oldest copy a redelivery just put back.
        if (string.Equals(overflow, "drop-head", StringComparison.Ordinal))
        {
            throw new BareWireConfigurationException(
                $"{endpoint}.x-overflow", "drop-head",
                "an endpoint queue overflow other than drop-head (a full queue would silently drop the oldest redelivered copy)");
        }

        // E3 (implicit): a length limit without x-overflow gets the broker default, which is drop-head.
        if (overflow is null
            && source.Arguments is not null
            && (source.Arguments.ContainsKey(MaxLengthKey) || source.Arguments.ContainsKey(MaxLengthBytesKey)))
        {
            throw new BareWireConfigurationException(
                $"{endpoint}.x-overflow", null,
                "an explicit endpoint queue overflow other than drop-head when x-max-length or x-max-length-bytes is "
                + "set (without x-overflow the broker defaults to drop-head and a full queue would silently drop the "
                + "oldest redelivered copy); use reject-publish or reject-publish-dlx");
        }

        SourceQueueType type = Classify(source, out string typeDescription);

        // E4: the native strategy needs a quorum source queue. Only a declared source queue can be checked.
        if (native && type != SourceQueueType.Quorum)
        {
            throw new BareWireConfigurationException(
                $"{endpoint}.x-queue-type", typeDescription, "a quorum endpoint queue (NativeDeliveryTime)");
        }

        if (!native && type == SourceQueueType.Classic)
        {
            warnings.Add(new DelayedRedeliveryStartupWarning(
                endpoint, DelayedRedeliveryStartupWarningKind.ClassicSourceQueue));
        }

        if (type == SourceQueueType.Quorum
            && !(source.Arguments is not null
                 && source.Arguments.TryGetValue(DeadLetterExchangeKey, out object? dlx)
                 && dlx is string))
        {
            warnings.Add(new DelayedRedeliveryStartupWarning(
                endpoint, DelayedRedeliveryStartupWarningKind.QuorumSourceQueueWithoutDeadLetterExchange));
        }
    }

    // A missing x-queue-type or the string "classic" is a classic queue, the string "quorum" a quorum queue, and any
    // other value (a stream, a value that is not a string) is neither.
    private static SourceQueueType Classify(QueueDeclaration queue, out string description)
    {
        if (queue.Arguments is null || !queue.Arguments.TryGetValue(QueueTypeKey, out object? value))
        {
            description = "classic";
            return SourceQueueType.Classic;
        }

        if (value is string text)
        {
            description = text;
            return text switch
            {
                "classic" => SourceQueueType.Classic,
                "quorum" => SourceQueueType.Quorum,
                _ => SourceQueueType.Other,
            };
        }

        description = value.GetType().FullName ?? value.GetType().Name;
        return SourceQueueType.Other;
    }

    private static QueueDeclaration? FindSourceQueue(string endpoint, TopologyDeclaration? topology)
    {
        if (topology is null)
        {
            return null;
        }

        foreach (QueueDeclaration queue in topology.Queues)
        {
            if (string.Equals(queue.Name, endpoint, StringComparison.Ordinal))
            {
                return queue;
            }
        }

        return null;
    }

    private static bool IsNative(DelayedRedeliveryDeclaration declaration)
    {
#pragma warning disable BWEXP0043 // The check reads the experimental strategy by design.
        return declaration.Strategy == RabbitMqDelayedRedeliveryStrategy.NativeDeliveryTime;
#pragma warning restore BWEXP0043
    }

    private static bool SameIntervals(IReadOnlyList<TimeSpan> left, IReadOnlyList<TimeSpan> right)
    {
        if (left.Count != right.Count)
        {
            return false;
        }

        for (int i = 0; i < left.Count; i++)
        {
            if (left[i].Ticks != right[i].Ticks)
            {
                return false;
            }
        }

        return true;
    }

    private static string FormatIntervals(IReadOnlyList<TimeSpan> intervals) =>
        string.Join(',', intervals.Select(static i => i.ToString("c", CultureInfo.InvariantCulture)));
}
