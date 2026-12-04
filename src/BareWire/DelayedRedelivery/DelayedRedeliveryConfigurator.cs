using BareWire.Abstractions.Configuration;

namespace BareWire.DelayedRedelivery;

/// <summary>
/// Core implementation of <see cref="IDelayedRedeliveryConfigurator"/>: accumulates intervals and exception
/// filters and builds an immutable <see cref="DelayedRedeliveryPolicy"/>. Not invoked directly by the
/// per-endpoint and per-consumer configurators — they hold the delegate and the policy is materialized
/// through <see cref="DelayedRedeliveryPolicyMaterializer"/> at startup.
/// </summary>
internal sealed class DelayedRedeliveryConfigurator : IDelayedRedeliveryConfigurator
{
    private readonly List<Type> _handled = [];
    private readonly List<Type> _ignored = [];
    private TimeSpan[] _intervals = [];
    private bool _fullRetryEachCycle;

    /// <inheritdoc />
    public IDelayedRedeliveryConfigurator Intervals(params TimeSpan[] intervals)
    {
        ArgumentNullException.ThrowIfNull(intervals);
        if (intervals.Length == 0)
        {
            throw new ArgumentException("At least one interval is required.", nameof(intervals));
        }

        _intervals = [.. intervals];
        return this;
    }

    /// <inheritdoc />
    public IDelayedRedeliveryConfigurator Handle<TException>() where TException : Exception
    {
        AddDistinct(_handled, typeof(TException));
        return this;
    }

    /// <inheritdoc />
    public IDelayedRedeliveryConfigurator Ignore<TException>() where TException : Exception
    {
        AddDistinct(_ignored, typeof(TException));
        return this;
    }

    /// <inheritdoc />
    public IDelayedRedeliveryConfigurator FullRetryEachCycle()
    {
        _fullRetryEachCycle = true;
        return this;
    }

    /// <summary>
    /// Builds the immutable policy from the accumulated state. When <see cref="Intervals"/> was never called
    /// the policy has zero levels (rejected by startup validation).
    /// </summary>
    /// <returns>A new policy; later calls on this configurator do not affect it.</returns>
    internal DelayedRedeliveryPolicy Build() => new(_intervals, _handled, _ignored, _fullRetryEachCycle);

    private static void AddDistinct(List<Type> list, Type type)
    {
        if (!list.Contains(type))
        {
            list.Add(type);
        }
    }
}
