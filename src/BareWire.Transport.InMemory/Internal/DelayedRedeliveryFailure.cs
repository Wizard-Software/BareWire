namespace BareWire.Transport.InMemory.Internal;

/// <summary>Why a delayed redelivery was lost inside the scheduler, as reported by <c>DelayedRedeliveryFailed</c>.</summary>
internal enum DelayedRedeliveryFailure
{
    /// <summary>Creating or arming the redelivery timer failed; the delivery was rolled back and dropped.</summary>
    ArmingFailed,

    /// <summary>The timer callback failed unexpectedly (an exception other than a rejected channel write).</summary>
    CallbackFailed,
}
