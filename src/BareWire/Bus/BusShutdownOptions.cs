namespace BareWire.Bus;

/// <summary>
/// Configures how long <see cref="BareWireBusControl.StopAsync"/> waits for in-flight work: for the
/// drain before consumer loops are cancelled (transport adapters that opt into the internal
/// graceful-drain coordination protocol) and for running handlers after that.
/// </summary>
internal sealed class BusShutdownOptions
{
    /// <summary>The drain limit applied when no <see cref="BusShutdownOptions"/> is registered.</summary>
    internal static readonly TimeSpan DefaultDrainTimeout = TimeSpan.FromSeconds(10);

    // The largest delay the underlying timer (used by CancellationTokenSource.CancelAfter and
    // Task.Delay) accepts is uint.MaxValue - 1 milliseconds (about 49.7 days). A caller-supplied
    // value larger than that would pass a simple "greater than zero" check yet throw
    // ArgumentOutOfRangeException once the drain timer is armed mid-shutdown, so the upper bound
    // is enforced here instead.
    private static readonly TimeSpan MaxDrainTimeout = TimeSpan.FromMilliseconds(uint.MaxValue - 1);

    /// <summary>
    /// Gets the maximum time <see cref="BareWireBusControl.StopAsync"/> waits for quiescence
    /// before cancelling consumer loops, for a transport adapter that implements the internal
    /// graceful-drain coordination protocol. Defaults to 10 seconds. After the consumer loops are
    /// cancelled it also limits the wait for running handlers, for every transport, when the token
    /// passed to <see cref="BareWireBusControl.StopAsync"/> cannot be cancelled.
    /// </summary>
    /// <remarks>
    /// Message publishing that happens outside of a consumer handler — for example a hosted
    /// service publishing on its own schedule while the bus is stopping — keeps the bus busy and
    /// can extend the drain up to this limit before consumer loops are cancelled.
    /// </remarks>
    public TimeSpan DrainTimeout
    {
        get;
        init
        {
            ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(value, TimeSpan.Zero);
            ArgumentOutOfRangeException.ThrowIfGreaterThan(value, MaxDrainTimeout);
            field = value;
        }
    } = DefaultDrainTimeout;

    /// <summary>
    /// Gets how long <see cref="BareWireBusControl.StopAsync"/> still waits after it has closed the bus under a
    /// running handler. Closing the bus fails a publish the handler is blocked in, so the handler ends and its
    /// message can be given back to the transport.
    /// </summary>
    public TimeSpan InterruptedHandlerGrace { get; init; } = TimeSpan.FromSeconds(5);
}
