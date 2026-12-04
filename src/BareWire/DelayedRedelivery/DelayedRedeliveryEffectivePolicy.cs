using BareWire.Abstractions.Configuration;

namespace BareWire.DelayedRedelivery;

/// <summary>
/// The single definition of which delayed redelivery configuration governs an endpoint. Startup only — it
/// materializes policies and must never be called per message.
/// </summary>
internal static class DelayedRedeliveryEffectivePolicy
{
    /// <summary>
    /// Returns <see langword="true"/> for a single-consumer endpoint: exactly one typed consumer registration
    /// and no raw consumers and no sagas. This is the only definition of "single consumer" used for
    /// delayed redelivery overrides.
    /// </summary>
    /// <param name="binding">The endpoint binding; must not be <see langword="null"/>.</param>
    /// <returns>Whether the endpoint has exactly one consumer of any kind.</returns>
    internal static bool IsSingleConsumerEndpoint(EndpointBinding binding)
    {
        ArgumentNullException.ThrowIfNull(binding);

        return binding.Consumers.Count == 1 && binding.RawConsumers.Count == 0 && binding.SagaTypes.Count == 0;
    }

    /// <summary>
    /// Selects the configuration delegate that governs the endpoint: on a single-consumer endpoint whose
    /// registration carries an override, that override; otherwise the endpoint-level delegate
    /// (<see langword="null"/> means the feature is off). An override on an endpoint that is not a
    /// single-consumer endpoint is never applied.
    /// </summary>
    /// <param name="binding">The endpoint binding; must not be <see langword="null"/>.</param>
    /// <returns>The governing delegate, or <see langword="null"/>.</returns>
    internal static Action<IDelayedRedeliveryConfigurator>? Resolve(EndpointBinding binding)
    {
        if (IsSingleConsumerEndpoint(binding)
            && binding.Consumers[0].ConfigureDelayedRedelivery is { } consumerOverride)
        {
            return consumerOverride;
        }

        return binding.ConfigureDelayedRedelivery;
    }

    /// <summary>
    /// Returns <see langword="true"/> when at least one registration carries an override while the endpoint is
    /// not a single-consumer endpoint — the configuration startup validation rejects.
    /// </summary>
    /// <param name="binding">The endpoint binding; must not be <see langword="null"/>.</param>
    /// <returns>Whether the endpoint carries an override that cannot be applied.</returns>
    internal static bool HasUnsupportedConsumerOverride(EndpointBinding binding)
    {
        if (IsSingleConsumerEndpoint(binding))
        {
            return false;
        }

        IReadOnlyList<ConsumerRegistration> consumers = binding.Consumers;
        for (int i = 0; i < consumers.Count; i++)
        {
            if (consumers[i].ConfigureDelayedRedelivery is not null)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Materializes the policy of the delegate chosen by <see cref="Resolve"/>. A new policy is built on every
    /// call.
    /// </summary>
    /// <param name="binding">The endpoint binding; must not be <see langword="null"/>.</param>
    /// <returns>The policy, or <see langword="null"/> when the feature is off for the endpoint.</returns>
    internal static DelayedRedeliveryPolicy? Materialize(EndpointBinding binding) =>
        DelayedRedeliveryPolicyMaterializer.Materialize(Resolve(binding));
}
