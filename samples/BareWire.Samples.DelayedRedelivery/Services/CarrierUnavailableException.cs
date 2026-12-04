namespace BareWire.Samples.DelayedRedelivery.Services;

/// <summary>
/// Transient failure raised while the simulated carrier API is down. Delayed redelivery is
/// configured to react to exactly this exception type.
/// </summary>
public sealed class CarrierUnavailableException : Exception
{
    /// <summary>Initializes a new instance for the given (already validated) shipment id.</summary>
    public CarrierUnavailableException(string shipmentId)
        : base($"Carrier API unavailable for shipment {shipmentId}.")
    {
    }

    /// <summary>Initializes a new instance with the default message.</summary>
    public CarrierUnavailableException()
        : base("Carrier API unavailable.")
    {
    }

    /// <summary>Initializes a new instance with a custom message.</summary>
    public CarrierUnavailableException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}
