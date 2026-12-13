using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using BareWire.Abstractions;
using BareWire.Abstractions.Topology;
using BareWire.Abstractions.Transport;

namespace BareWire.UnitTests.Core.Bus;

/// <summary>
/// Transport double for tests that send too many messages for a substitute, which keeps every call it receives.
/// Bodies are 4-byte little-endian ids; <see cref="SentIds"/> is written only by the publisher loop.
/// </summary>
internal sealed class RecordingTransportAdapter : ITransportAdapter, IGracefulDrainTransport
{
    public List<int> SentIds { get; } = [];

    /// <summary>Runs before a batch is recorded; a batch whose hook throws is not recorded.</summary>
    public Func<CancellationToken, Task>? OnSend { get; set; }

    public string TransportName => "test";

    public TransportCapabilities Capabilities => TransportCapabilities.None;

    public async Task<IReadOnlyList<SendResult>> SendBatchAsync(
        IReadOnlyList<OutboundMessage> messages, CancellationToken cancellationToken = default)
    {
        if (OnSend is not null)
            await OnSend(cancellationToken);

        foreach (OutboundMessage message in messages)
            SentIds.Add(BinaryPrimitives.ReadInt32LittleEndian(message.Body.Span));

        return [];
    }

    public async IAsyncEnumerable<InboundMessage> ConsumeAsync(
        string endpointName,
        FlowControlOptions flowControl,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        await Task.Delay(Timeout.Infinite, cancellationToken);
        yield break;
    }

    public Task SettleAsync(
        SettlementAction action, InboundMessage message, CancellationToken cancellationToken = default)
        => Task.CompletedTask;

    public Task DeployTopologyAsync(TopologyDeclaration topology, CancellationToken cancellationToken = default)
        => Task.CompletedTask;

    public Task DrainAsync(TimeSpan timeout, CancellationToken cancellationToken = default) => Task.CompletedTask;
}
