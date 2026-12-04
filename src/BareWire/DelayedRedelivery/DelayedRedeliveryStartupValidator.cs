using System.Globalization;
using BareWire.Abstractions;
using BareWire.Abstractions.Configuration;
using BareWire.Abstractions.Exceptions;
using BareWire.Abstractions.Transport;
using BareWire.Pipeline.Retry;
using Microsoft.Extensions.Logging;

namespace BareWire.DelayedRedelivery;

/// <summary>
/// Startup only. Validates the delayed redelivery configuration of every endpoint (fail-fast with
/// <see cref="BareWireConfigurationException"/>), logs advisory warnings once every check has passed, and
/// returns the accepted policies indexed like the bindings (<see langword="null"/> = the feature is off for
/// that endpoint). The returned instances are the ones the endpoint stage must receive — they are never
/// materialized a second time. Never call it per message.
/// </summary>
internal static partial class DelayedRedeliveryStartupValidator
{
    /// <summary>The maximum number of delayed redelivery levels an endpoint may configure.</summary>
    internal const int MaxLevels = 20;

    private const string IntervalsExpected = "1..20 intervals, each greater than 00:00:00";

    /// <summary>
    /// Validates the registered interval constraints and every endpoint binding, in this order: the
    /// constraints themselves (independent of any endpoint), then per endpoint — unsupported consumer
    /// override, transport capability, policy materialization, level count, interval range, and the
    /// registered constraints. Warnings are emitted only when no check failed.
    /// </summary>
    /// <param name="bindings">The endpoint bindings, in the order the bus starts them.</param>
    /// <param name="adapter">The transport adapter the endpoints consume from.</param>
    /// <param name="constraints">The interval constraints registered by transports and packages.</param>
    /// <param name="logger">The logger the warnings are written to.</param>
    /// <returns>The accepted policies, one entry per binding (same index), <see langword="null"/> when off.</returns>
    /// <exception cref="BareWireConfigurationException">Any check fails.</exception>
    internal static DelayedRedeliveryPolicy?[] Validate(
        IReadOnlyList<EndpointBinding> bindings,
        ITransportAdapter adapter,
        IReadOnlyList<IDelayedRedeliveryIntervalConstraint> constraints,
        ILogger logger)
    {
        ArgumentNullException.ThrowIfNull(bindings);
        ArgumentNullException.ThrowIfNull(adapter);
        ArgumentNullException.ThrowIfNull(constraints);
        ArgumentNullException.ThrowIfNull(logger);

        // Step 0: the registered constraints are validated, not trusted. Each property is read exactly once;
        // the snapshot is what every later check and warning uses.
        ConstraintSnapshot[] snapshots = SnapshotConstraints(constraints);

        DelayedRedeliveryPolicy?[] policies = new DelayedRedeliveryPolicy?[bindings.Count];
        List<PendingWarning>? warnings = null;

        for (int index = 0; index < bindings.Count; index++)
        {
            EndpointBinding binding = bindings[index];
            string endpoint = binding.EndpointName;

            // Check 1: independent of Resolve, so an override that would be silently ignored is rejected even
            // when the endpoint has no delegate of its own.
            if (DelayedRedeliveryEffectivePolicy.HasUnsupportedConsumerOverride(binding))
            {
                throw new BareWireConfigurationException(
                    optionName: $"{endpoint}.UseDelayedRedelivery",
                    optionValue: $"consumer override on {DescribeOverridingConsumers(binding)}",
                    expectedValue: "a consumer-level UseDelayedRedelivery only on an endpoint with exactly "
                        + "one consumer");
            }

            Action<IDelayedRedeliveryConfigurator>? configure = DelayedRedeliveryEffectivePolicy.Resolve(binding);
            if (configure is null)
            {
                continue;
            }

            // Check 3: flag first, then the interface, and only then a single MaxDelay read — a wrapping adapter
            // always implements the interface but its MaxDelay throws when the inner adapter does not.
            if ((adapter.Capabilities & TransportCapabilities.DelayedRedelivery) == 0
                || adapter is not IDelayedRedeliveryTransport delayedTransport)
            {
                throw new BareWireConfigurationException(
                    optionName: $"{endpoint}.UseDelayedRedelivery",
                    optionValue: adapter.TransportName,
                    expectedValue: "a transport with TransportCapabilities.DelayedRedelivery");
            }

            TimeSpan maxDelay = delayedTransport.MaxDelay;

            DelayedRedeliveryPolicy? policy = Materialize(configure, endpoint);
            if (policy is null)
            {
                continue;
            }

            IReadOnlyList<TimeSpan> intervals = policy.Intervals;
            if (policy.LevelCount is 0 or > MaxLevels)
            {
                throw new BareWireConfigurationException(
                    optionName: $"{endpoint}.DelayedRedelivery.Intervals",
                    optionValue: $"{policy.LevelCount.ToString(CultureInfo.InvariantCulture)} level(s)",
                    expectedValue: "1..20 intervals");
            }

            for (int i = 0; i < intervals.Count; i++)
            {
                TimeSpan interval = intervals[i];
                if (interval <= TimeSpan.Zero || interval > maxDelay)
                {
                    throw new BareWireConfigurationException(
                        optionName: IntervalOptionName(endpoint, i),
                        optionValue: DescribeLevel(i, interval),
                        expectedValue: $"greater than 00:00:00 and at most {Format(maxDelay)} "
                            + $"({adapter.TransportName})");
                }
            }

            // Every interval is positive here, so the saturating sum never sees a negative component.
            long scheduleTicks = SumTicks(intervals);
            EnforceConstraints(endpoint, intervals, scheduleTicks, snapshots);

            policies[index] = policy;

            // Warnings are only buffered here; they are written after the whole pass succeeded.
            CollectWarnings(binding, snapshots, ref warnings);
        }

        if (warnings is not null)
        {
            for (int i = 0; i < warnings.Count; i++)
            {
                Emit(logger, warnings[i]);
            }
        }

        return policies;
    }

    private static ConstraintSnapshot[] SnapshotConstraints(
        IReadOnlyList<IDelayedRedeliveryIntervalConstraint> constraints)
    {
        ConstraintSnapshot[] snapshots = new ConstraintSnapshot[constraints.Count];
        for (int k = 0; k < snapshots.Length; k++)
        {
            IDelayedRedeliveryIntervalConstraint? constraint = constraints[k];
            if (constraint is null)
            {
                throw new BareWireConfigurationException(
                    optionName: $"DelayedRedeliveryIntervalConstraints[{k.ToString(CultureInfo.InvariantCulture)}]",
                    optionValue: "null",
                    expectedValue: "a non-null IDelayedRedeliveryIntervalConstraint");
            }

            Type type = constraint.GetType();
            string typeName = type.FullName ?? type.Name;
            TimeSpan minimum = constraint.MinimumInterval;
            TimeSpan? maximumSpan = constraint.MaximumSpan;
            string source = constraint.Source;

            if (minimum < TimeSpan.Zero)
            {
                throw new BareWireConfigurationException(
                    optionName: $"{typeName}.MinimumInterval",
                    optionValue: Format(minimum),
                    expectedValue: "zero or greater");
            }

            if (maximumSpan is { } span && span <= TimeSpan.Zero)
            {
                throw new BareWireConfigurationException(
                    optionName: $"{typeName}.MaximumSpan",
                    optionValue: Format(span),
                    expectedValue: "greater than 00:00:00 when set");
            }

            if (string.IsNullOrWhiteSpace(source))
            {
                throw new BareWireConfigurationException(
                    optionName: $"{typeName}.Source",
                    optionValue: source ?? "null",
                    expectedValue: "a non-empty description of the constraint's origin");
            }

            snapshots[k] = new ConstraintSnapshot(minimum, maximumSpan, source);
        }

        return snapshots;
    }

    private static DelayedRedeliveryPolicy? Materialize(
        Action<IDelayedRedeliveryConfigurator> configure,
        string endpoint)
    {
        try
        {
            return DelayedRedeliveryPolicyMaterializer.Materialize(configure);
        }
        catch (ArgumentException ex)
        {
            // Covers ArgumentNullException and ArgumentOutOfRangeException thrown by the configurator
            // (for example an empty Intervals() call). Other exceptions from the delegate propagate unchanged.
            throw new BareWireConfigurationException(
                optionName: $"{endpoint}.UseDelayedRedelivery",
                expectedValue: IntervalsExpected,
                innerException: ex);
        }
    }

    private static void EnforceConstraints(
        string endpoint,
        IReadOnlyList<TimeSpan> intervals,
        long scheduleTicks,
        ConstraintSnapshot[] snapshots)
    {
        for (int k = 0; k < snapshots.Length; k++)
        {
            ConstraintSnapshot constraint = snapshots[k];

            for (int i = 0; i < intervals.Count; i++)
            {
                if (intervals[i] < constraint.MinimumInterval)
                {
                    throw new BareWireConfigurationException(
                        optionName: IntervalOptionName(endpoint, i),
                        optionValue: DescribeLevel(i, intervals[i]),
                        expectedValue: $"at least {Format(constraint.MinimumInterval)} "
                            + $"(required by {constraint.Source})");
                }
            }

            if (constraint.MaximumSpan is { } span && scheduleTicks >= span.Ticks)
            {
                throw new BareWireConfigurationException(
                    optionName: $"{endpoint}.DelayedRedelivery.Intervals",
                    optionValue: $"total {Format(TimeSpan.FromTicks(scheduleTicks))}",
                    expectedValue: $"a total less than {Format(span)} (required by {constraint.Source})");
            }
        }
    }

    private static void CollectWarnings(
        EndpointBinding binding,
        ConstraintSnapshot[] snapshots,
        ref List<PendingWarning>? warnings)
    {
        string endpoint = binding.EndpointName;

        // W1: a redelivered copy runs every consumer again, so only multi-consumer endpoints are advised.
        int consumerCount = binding.Consumers.Count + binding.RawConsumers.Count + binding.SagaTypes.Count;
        if (consumerCount > 1)
        {
            (warnings ??= []).Add(PendingWarning.MultipleConsumers(endpoint, consumerCount));
        }

        // W2: only with registered constraints; the total in-process retry delay is computed once per endpoint.
        if (snapshots.Length > 0)
        {
            long retryTicks = MaxInProcessRetryTicks(binding);
            if (retryTicks > 0)
            {
                TimeSpan retryDelay = TimeSpan.FromTicks(retryTicks);
                for (int k = 0; k < snapshots.Length; k++)
                {
                    if (retryTicks >= snapshots[k].MinimumInterval.Ticks)
                    {
                        (warnings ??= []).Add(PendingWarning.RetryExceedsMinimum(
                            endpoint, retryDelay, snapshots[k].MinimumInterval, snapshots[k].Source));
                    }
                }
            }
        }

        // W3: the per-key poison contract of ordered consumption interferes with delayed redelivery.
        if (binding.Ordering is { MaxDeliveryAttempts: > 0 } ordering)
        {
            (warnings ??= []).Add(PendingWarning.OrderedMaxDeliveryAttempts(endpoint, ordering.MaxDeliveryAttempts));
        }
    }

    // The largest total in-process retry delay any consumer of the endpoint can accumulate. The endpoint-level
    // retry counts only when at least one consumer uses it (raw consumer, saga, or a typed consumer without its
    // own ConfigureRetry — a consumer's ConfigureRetry replaces the endpoint retry). This invokes the consumer
    // retry delegates once more at startup (the third time after the retry validation and the endpoint runner);
    // the cost is trivial (at most 100 attempts per consumer) and correctness of the delegates is guaranteed
    // by the retry validation that runs earlier in the start sequence, so there is deliberately no catch here.
    // For an exponential policy with jitter the result is approximate, which is acceptable for an advisory.
    private static long MaxInProcessRetryTicks(EndpointBinding binding)
    {
        long max = 0;

        bool endpointRetryUsed = binding.RawConsumers.Count > 0 || binding.SagaTypes.Count > 0;
        for (int i = 0; i < binding.Consumers.Count; i++)
        {
            if (binding.Consumers[i].ConfigureRetry is null)
            {
                endpointRetryUsed = true;
                break;
            }
        }

        if (endpointRetryUsed && binding.RetryCount > 0)
        {
            long perAttempt = Math.Max(binding.RetryInterval.Ticks, 0);
            max = perAttempt > long.MaxValue / binding.RetryCount ? long.MaxValue : perAttempt * binding.RetryCount;
        }

        for (int i = 0; i < binding.Consumers.Count; i++)
        {
            Action<IRetryConfigurator>? configureRetry = binding.Consumers[i].ConfigureRetry;
            if (configureRetry is null)
            {
                continue;
            }

            RetryPolicy? retry = RetryPolicyMaterializer.Materialize(configureRetry);
            if (retry is null)
            {
                continue;
            }

            long total = 0;
            for (int attempt = 0; attempt < retry.MaxRetries; attempt++)
            {
                total = AddSaturating(total, RetryPolicyLimits.Clamp(retry.GetDelay(attempt)).Ticks);
            }

            max = Math.Max(max, total);
        }

        return max;
    }

    private static long SumTicks(IReadOnlyList<TimeSpan> intervals)
    {
        long sum = 0;
        for (int i = 0; i < intervals.Count; i++)
        {
            sum = AddSaturating(sum, intervals[i].Ticks);
        }

        return sum;
    }

    // Both operands are non-negative, so the only way to overflow is to exceed long.MaxValue; saturate instead
    // of throwing (no checked arithmetic, no try/catch).
    private static long AddSaturating(long sum, long ticks) =>
        ticks > long.MaxValue - sum ? long.MaxValue : sum + ticks;

    private static string DescribeOverridingConsumers(EndpointBinding binding)
    {
        List<string> names = [];
        for (int i = 0; i < binding.Consumers.Count; i++)
        {
            ConsumerRegistration registration = binding.Consumers[i];
            if (registration.ConfigureDelayedRedelivery is not null)
            {
                names.Add(registration.ConsumerType.FullName ?? registration.ConsumerType.Name);
            }
        }

        return string.Join(", ", names);
    }

    private static string IntervalOptionName(string endpoint, int index) =>
        $"{endpoint}.DelayedRedelivery.Intervals[{index.ToString(CultureInfo.InvariantCulture)}]";

    private static string DescribeLevel(int index, TimeSpan interval) =>
        $"level {(index + 1).ToString(CultureInfo.InvariantCulture)}: {Format(interval)}";

    private static string Format(TimeSpan value) => value.ToString("c", CultureInfo.InvariantCulture);

    private static void Emit(ILogger logger, PendingWarning warning)
    {
        switch (warning.Kind)
        {
            case WarningKind.MultipleConsumers:
                LogMultipleConsumers(logger, warning.EndpointName, warning.Count);
                break;
            case WarningKind.RetryExceedsMinimum:
                LogRetryExceedsMinimumInterval(
                    logger, warning.EndpointName, warning.RetryDelay, warning.MinimumInterval, warning.Source);
                break;
            case WarningKind.OrderedMaxDeliveryAttemptsOne:
                LogOrderedRedeliveryEffectivelyOff(logger, warning.EndpointName, warning.Count);
                break;
            case WarningKind.OrderedMaxDeliveryAttemptsMany:
                LogOrderedPoisonNeverParks(logger, warning.EndpointName, warning.Count);
                break;
        }
    }

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Endpoint {EndpointName} uses delayed redelivery with {ConsumerCount} consumers; a redelivered "
            + "copy runs every consumer again, so non-transactional side effects must be idempotent.")]
    private static partial void LogMultipleConsumers(ILogger logger, string endpointName, int consumerCount);

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Endpoint {EndpointName}: the total in-process retry delay {RetryDelay} is at least the minimum "
            + "delayed redelivery interval {MinimumInterval} required by {Source}; the constraint may expire while "
            + "the message is still being retried.")]
    private static partial void LogRetryExceedsMinimumInterval(
        ILogger logger, string endpointName, TimeSpan retryDelay, TimeSpan minimumInterval, string source);

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Endpoint {EndpointName} uses delayed redelivery with ordered consumption and "
            + "MaxDeliveryAttempts {MaxDeliveryAttempts}; every first failure is parked, so delayed redelivery is "
            + "effectively off for this endpoint.")]
    private static partial void LogOrderedRedeliveryEffectivelyOff(
        ILogger logger, string endpointName, int maxDeliveryAttempts);

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Endpoint {EndpointName} uses delayed redelivery with ordered consumption and "
            + "MaxDeliveryAttempts {MaxDeliveryAttempts}; the acknowledgement after each republish resets the "
            + "per-key attempt counter, so the poison contract never parks a message and a permanently failing key "
            + "head goes through all delayed redelivery levels to the dead-letter queue.")]
    private static partial void LogOrderedPoisonNeverParks(
        ILogger logger, string endpointName, int maxDeliveryAttempts);

    private readonly record struct ConstraintSnapshot(TimeSpan MinimumInterval, TimeSpan? MaximumSpan, string Source);

    private enum WarningKind
    {
        MultipleConsumers,
        RetryExceedsMinimum,
        OrderedMaxDeliveryAttemptsOne,
        OrderedMaxDeliveryAttemptsMany,
    }

    private readonly record struct PendingWarning(
        WarningKind Kind,
        string EndpointName,
        int Count,
        TimeSpan RetryDelay,
        TimeSpan MinimumInterval,
        string Source)
    {
        internal static PendingWarning MultipleConsumers(string endpointName, int consumerCount) =>
            new(WarningKind.MultipleConsumers, endpointName, consumerCount, default, default, string.Empty);

        internal static PendingWarning RetryExceedsMinimum(
            string endpointName, TimeSpan retryDelay, TimeSpan minimumInterval, string source) =>
            new(WarningKind.RetryExceedsMinimum, endpointName, 0, retryDelay, minimumInterval, source);

        internal static PendingWarning OrderedMaxDeliveryAttempts(string endpointName, int threshold) =>
            new(
                threshold == 1
                    ? WarningKind.OrderedMaxDeliveryAttemptsOne
                    : WarningKind.OrderedMaxDeliveryAttemptsMany,
                endpointName,
                threshold,
                default,
                default,
                string.Empty);
    }
}
