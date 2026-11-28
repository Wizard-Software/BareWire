namespace BareWire.Abstractions.Transport;

/// <summary>
/// Lets a transport adapter prepare its broker resources while the bus starts, before topology
/// deployment and before any publish or consume loop runs.
/// </summary>
/// <remarks>
/// This is an internal coordination protocol between the bus control and transport adapters, in the same way
/// as <see cref="IGracefulDrainTransport"/>. It is not part of the public <see cref="ITransportAdapter"/>
/// surface.
/// </remarks>
internal interface ITransportStartHook
{
    /// <summary>
    /// Prepares the transport for a bus that is starting.
    /// </summary>
    /// <param name="context">What the bus requires from the transport while it starts.</param>
    /// <param name="cancellationToken">Cancels the preparation; the bus start then fails.</param>
    /// <returns>A task that completes when the transport is prepared.</returns>
    Task OnBusStartingAsync(TransportStartContext context, CancellationToken cancellationToken);
}

/// <summary>
/// Start requirements the bus passes to <see cref="ITransportStartHook"/>; later start checks extend it.
/// </summary>
/// <param name="DelayedRedeliveryEndpoints">
/// Names of the receive endpoints that start and use delayed redelivery.
/// </param>
internal sealed record TransportStartContext(IReadOnlyList<string> DelayedRedeliveryEndpoints)
{
    /// <summary>Gets a value indicating whether a failure to prepare the transport must fail the bus start.</summary>
    public bool FailFastRequired => DelayedRedeliveryEndpoints.Count > 0;
}
