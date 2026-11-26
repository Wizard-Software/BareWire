using BareWire.Abstractions.Configuration;

namespace BareWire.DelayedRedelivery;

/// <summary>
/// Turns the deferred delayed-redelivery configuration carried on an endpoint binding or consumer
/// registration into a <see cref="DelayedRedeliveryPolicy"/>. Startup only — never call it per message.
/// </summary>
internal static class DelayedRedeliveryPolicyMaterializer
{
    /// <summary>
    /// Materializes <paramref name="configure"/>. Every call runs the delegate and builds a NEW policy
    /// instance (no caching); the instance that startup validation accepted is the one that must be handed
    /// to the stage, so do not materialize a second time for the runtime. Exceptions thrown by the delegate
    /// propagate (fail-fast at startup).
    /// </summary>
    /// <param name="configure">The deferred configuration, or <see langword="null"/> when the feature is off.</param>
    /// <returns>The policy, or <see langword="null"/> when <paramref name="configure"/> is <see langword="null"/>.</returns>
    internal static DelayedRedeliveryPolicy? Materialize(Action<IDelayedRedeliveryConfigurator>? configure)
    {
        if (configure is null)
        {
            return null;
        }

        DelayedRedeliveryConfigurator configurator = new();
        configure(configurator);
        return configurator.Build();
    }
}
