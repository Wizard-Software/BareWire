namespace BareWire.Transport.RabbitMQ.Internal;

/// <summary>
/// Header and arithmetic of the native RabbitMQ delivery-time strategy.
/// </summary>
internal static class NativeDeliveryTime
{
    /// <summary>The message header in which RabbitMQ reads the time a copy may be delivered.</summary>
    internal const string HeaderName = "x-opt-delivery-time";

    /// <summary>
    /// Computes the Unix time in milliseconds at which the broker may deliver the copy. The delay is rounded up to
    /// the next millisecond so the copy is never due before the requested delay has elapsed.
    /// </summary>
    /// <param name="now">The current time.</param>
    /// <param name="delay">The requested delay; positive and bounded by the caller.</param>
    /// <returns>The due time as Unix milliseconds.</returns>
    internal static long ComputeDueUnixMilliseconds(DateTimeOffset now, TimeSpan delay)
    {
        long delayMs = (delay.Ticks + TimeSpan.TicksPerMillisecond - 1) / TimeSpan.TicksPerMillisecond;
        return now.ToUnixTimeMilliseconds() + delayMs;
    }
}
