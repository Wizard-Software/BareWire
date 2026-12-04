using BareWire.Abstractions.Transport;

namespace BareWire.Outbox;

/// <summary>
/// Interval limits the inbox places on delayed redelivery: a redelivered copy must arrive after the
/// inbox claim expired (lock timeout plus a clock-skew margin) and before the processed row is purged.
/// </summary>
internal sealed class InboxDelayedRedeliveryIntervalConstraint : IDelayedRedeliveryIntervalConstraint
{
    internal static readonly TimeSpan MinimumMargin = TimeSpan.FromSeconds(5);

    /// <summary>The margin is one tenth (10 %) of <see cref="OutboxOptions.InboxLockTimeout"/>.</summary>
    internal const long MarginDivisor = 10;

    internal InboxDelayedRedeliveryIntervalConstraint(OutboxOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        MinimumInterval = ComputeMinimumInterval(options.InboxLockTimeout);
        MaximumSpan = options.InboxRetention;
        Source = $"the Outbox inbox (InboxLockTimeout {options.InboxLockTimeout:c} plus a margin of "
            + $"max(5 s, 10 %), InboxRetention {options.InboxRetention:c})";
    }

    /// <inheritdoc />
    public TimeSpan MinimumInterval { get; }

    /// <inheritdoc />
    public TimeSpan? MaximumSpan { get; }

    /// <inheritdoc />
    public string Source { get; }

    // Saturating: lockTimeout + max(5 s, lockTimeout / 10), never overflowing TimeSpan.MaxValue.
    internal static TimeSpan ComputeMinimumInterval(TimeSpan lockTimeout)
    {
        long lockTicks = Math.Max(lockTimeout.Ticks, 0);
        long marginTicks = Math.Max(MinimumMargin.Ticks, lockTicks / MarginDivisor);

        return lockTicks > long.MaxValue - marginTicks
            ? TimeSpan.MaxValue
            : TimeSpan.FromTicks(lockTicks + marginTicks);
    }
}
