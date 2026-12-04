using System.Collections.Concurrent;

namespace BareWire.Samples.DelayedRedelivery.Services;

/// <summary>
/// Simulated carrier API whose outage is configured per shipment. The outage window of a shipment starts
/// at the first <see cref="Dispatch"/> call for it (not when the shipment is submitted), so the scenario
/// does not depend on application start-up time or broker latency.
/// </summary>
internal sealed class CarrierGateway(TimeProvider timeProvider)
{
    /// <summary>Demo bound on the number of shipments tracked by one process.</summary>
    internal const int MaxTrackedShipments = 1000;

    private readonly ConcurrentDictionary<string, OutageWindow> _outages = new(StringComparer.Ordinal);
    private int _reserved;

    /// <summary>
    /// Registers the outage length for one shipment. Returns <see langword="false"/> when the bound is
    /// reached or the shipment is already tracked.
    /// </summary>
    public bool BeginOutage(string shipmentId, TimeSpan outage)
    {
        if (Interlocked.Increment(ref _reserved) > MaxTrackedShipments)
        {
            Interlocked.Decrement(ref _reserved);
            return false;
        }

        if (!_outages.TryAdd(shipmentId, new OutageWindow(outage)))
        {
            Interlocked.Decrement(ref _reserved);
            return false;
        }

        return true;
    }

    /// <summary>
    /// Rolls back <see cref="BeginOutage"/> when the shipment could not be handed to the bus. The slot is
    /// released only when an entry was actually removed.
    /// </summary>
    public void EndOutage(string shipmentId)
    {
        if (_outages.TryRemove(shipmentId, out _))
        {
            Interlocked.Decrement(ref _reserved);
        }
    }

    /// <summary>
    /// Calls the simulated carrier. Lookup only: it never inserts entries, so the bound cannot be bypassed
    /// and an untracked shipment id simply succeeds. The first call for a tracked shipment starts its
    /// outage window.
    /// </summary>
    /// <exception cref="CarrierUnavailableException">The outage window of the shipment is still open.</exception>
    public void Dispatch(string shipmentId)
    {
        if (!_outages.TryGetValue(shipmentId, out OutageWindow? window))
        {
            return;
        }

        long now = Math.Max(timeProvider.GetTimestamp(), 1);
        long previous = Interlocked.CompareExchange(ref window.StartTimestamp, now, 0);
        long start = previous == 0 ? now : previous;

        if (timeProvider.GetElapsedTime(start, now) < window.Outage)
        {
            throw new CarrierUnavailableException(shipmentId);
        }
    }

    private sealed class OutageWindow(TimeSpan outage)
    {
        public readonly TimeSpan Outage = outage;

        // 0 = the window has not started yet; set exactly once by the first Dispatch call.
        public long StartTimestamp;
    }
}
