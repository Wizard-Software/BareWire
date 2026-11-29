using BareWire.Abstractions.Topology;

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
/// <param name="Topology">
/// The topology the bus deploys right after the hook returns; <see langword="null"/> when the bus deploys nothing.
/// </param>
/// <param name="DelayedRedeliverySchedules">
/// The delayed-redelivery intervals of every endpoint in <paramref name="DelayedRedeliveryEndpoints"/>, keyed by
/// endpoint name. <see langword="null"/> means the context does not come from the bus, and the transport skips the
/// topology validation.
/// </param>
internal sealed record TransportStartContext(
    IReadOnlyList<string> DelayedRedeliveryEndpoints,
    TopologyDeclaration? Topology = null,
    IReadOnlyDictionary<string, IReadOnlyList<TimeSpan>>? DelayedRedeliverySchedules = null)
{
    /// <summary>Gets a value indicating whether a failure to prepare the transport must fail the bus start.</summary>
    public bool FailFastRequired => DelayedRedeliveryEndpoints.Count > 0;
}
