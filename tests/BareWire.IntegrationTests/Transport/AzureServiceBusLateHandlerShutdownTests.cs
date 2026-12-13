using AwesomeAssertions;
using Azure.Messaging.ServiceBus;
using BareWire.Abstractions.Topology;
using BareWire.Transport.AzureServiceBus;
using BareWire.Transport.AzureServiceBus.Topology;
using Xunit;

namespace BareWire.IntegrationTests.Transport;

/// <summary>
/// Proves on a real Azure Service Bus endpoint (emulator) that a message whose handler ends long after the bus began
/// to stop is still completed. The lock lasts 60 seconds, so peeking the queue shows a message that was not completed.
/// </summary>
[Trait("Category", "AzureServiceBus")]
public sealed class AzureServiceBusLateHandlerShutdownTests
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task StopAsync_HandlerEndsLongAfterStop_MessageIsCompleted(bool sessions, bool ordered)
    {
        AzureServiceBusTestEnvironment.SkipIfUnavailable();

        // Arrange
        using CancellationTokenSource cts = CancellationTokenSource.CreateLinkedTokenSource(
            TestContext.Current.CancellationToken);
        cts.CancelAfter(TimeSpan.FromSeconds(120));
        string queue = $"test-late-{Guid.NewGuid():N}";
        await using ServiceBusClient raw = new(AzureServiceBusTestEnvironment.ConnectionString!);
        try
        {
            await using (AzureServiceBusTransportAdapter provisioner =
                AzureServiceBusTestEnvironment.CreateSasAdapter())
            {
                await provisioner.DeployTopologyAsync(NewTopology(queue, sessions), cts.Token);
            }

            await SendAsync(raw, queue, sessions, cts.Token);

            // Act
            int invocations = await LateHandlerShutdownScenario.RunAsync(
                services => services.AddBareWireAzureServiceBus(asb =>
                {
                    asb.UseSasAuth(AzureServiceBusTestEnvironment.ConnectionString!);
                    if (sessions)
                        asb.UseSessions();
                    asb.ReceiveEndpoint(queue, e => LateHandlerShutdownScenario.ConfigureEndpoint(e, ordered));
                }),
                cts.Token);

            // Assert
            await using ServiceBusReceiver receiver = sessions
                ? await raw.AcceptSessionAsync(queue, "s-1", cancellationToken: cts.Token)
                : raw.CreateReceiver(queue);
            ServiceBusReceivedMessage? left = await receiver.PeekMessageAsync(cancellationToken: cts.Token);
            invocations.Should().Be(1);
            left.Should().BeNull("the handler finished its work, so the message must be completed");
        }
        finally
        {
            await AzureServiceBusTestEnvironment.TryDeleteQueueAsync(queue, CancellationToken.None);
        }
    }

    private static async Task SendAsync(ServiceBusClient raw, string queue, bool sessions, CancellationToken ct)
    {
        BareWire.Abstractions.Transport.OutboundMessage source = LateHandlerShutdownScenario.NewMessage(queue);
        var message = new ServiceBusMessage(new BinaryData(source.Body)) { ContentType = source.ContentType };
        foreach ((string key, string value) in source.Headers)
            message.ApplicationProperties[key] = value;
        if (sessions)
            message.SessionId = "s-1";

        await using ServiceBusSender sender = raw.CreateSender(queue);
        await sender.SendMessageAsync(message, ct);
    }

    private static TopologyDeclaration NewTopology(string queue, bool sessions) => new()
    {
        Queues =
        [
            new QueueDeclaration(
                Name: queue,
                Durable: true,
                Arguments: new Dictionary<string, object>
                {
                    [AzureServiceBusTopologyArguments.LockDuration] = TimeSpan.FromSeconds(60),
                    [AzureServiceBusTopologyArguments.MaxDeliveryCount] = 10,
                    [AzureServiceBusTopologyArguments.RequiresSession] = sessions,
                }),
        ],
    };
}
