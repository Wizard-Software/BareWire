using System.Text;
using AwesomeAssertions;
using BareWire.Abstractions;
using BareWire.Abstractions.Topology;
using BareWire.Abstractions.Transport;
using BareWire.Transport.RabbitMQ;
using Microsoft.Extensions.Logging.Abstractions;

namespace BareWire.IntegrationTests.Transport;

/// <summary>
/// Integration tests for <see cref="RabbitMqTransportAdapter"/> lifecycle:
/// lazy connection init, graceful dispose, capabilities, and transport name.
/// All tests use a real RabbitMQ instance provisioned via <see cref="AspireFixture"/>.
/// </summary>
public sealed class RabbitMqTransportAdapterTests(AspireFixture fixture)
    : IClassFixture<AspireFixture>
{
    // ── Factory ───────────────────────────────────────────────────────────────

    private RabbitMqTransportAdapter CreateAdapter(Action<RabbitMqTransportOptions>? configure = null)
    {
        var options = new RabbitMqTransportOptions
        {
            ConnectionString = fixture.GetRabbitMqConnectionString(),
        };
        configure?.Invoke(options);
        return new RabbitMqTransportAdapter(options, NullLogger<RabbitMqTransportAdapter>.Instance);
    }

    private static OutboundMessage MakeMessage(string routingKey = "test-lifecycle") =>
        new(
            routingKey: routingKey,
            // An empty BW-Exchange explicitly targets the AMQP default exchange; the adapter rejects a
            // message when neither this header nor the DefaultExchange option resolves an exchange.
            headers: new Dictionary<string, string> { ["BW-Exchange"] = "" },
            body: Encoding.UTF8.GetBytes("{\"ping\":true}"),
            contentType: "application/json");

    private static async Task DeployMinimalTopologyAsync(
        RabbitMqTransportAdapter adapter,
        string queueName,
        CancellationToken ct)
    {
        var configurator = new RabbitMqTopologyConfigurator();
        configurator.DeclareQueue(queueName);
        TopologyDeclaration topology = configurator.Build();
        await adapter.DeployTopologyAsync(topology, ct);
    }

    // ── TransportName ─────────────────────────────────────────────────────────

    [Fact]
    public async Task TransportName_ReturnsRabbitMQ()
    {
        // Arrange — no I/O needed; just verify the property before any connection is opened
        await using RabbitMqTransportAdapter adapter = CreateAdapter();

        // Act + Assert
        adapter.TransportName.Should().Be("RabbitMQ");
    }

    // ── Capabilities ──────────────────────────────────────────────────────────

    [Fact]
    public async Task Capabilities_ReturnsExpectedFlags()
    {
        // Arrange — no I/O needed; capabilities are compile-time constants
        await using RabbitMqTransportAdapter adapter = CreateAdapter();

        // Act
        TransportCapabilities capabilities = adapter.Capabilities;

        // Assert
        capabilities.Should().HaveFlag(TransportCapabilities.PublisherConfirms);
        capabilities.Should().HaveFlag(TransportCapabilities.DlqNative);
        capabilities.Should().HaveFlag(TransportCapabilities.FlowControl);
    }

    // ── SendBatchAsync — lazy init ─────────────────────────────────────────────

    [Fact]
    public async Task SendBatchAsync_FirstCall_EstablishesConnection()
    {
        // Arrange
        using CancellationTokenSource cts = new(TimeSpan.FromSeconds(30));
        await using RabbitMqTransportAdapter adapter = CreateAdapter();

        string queueName = $"test-lazy-init-{Guid.NewGuid():N}";
        await DeployMinimalTopologyAsync(adapter, queueName, cts.Token);

        OutboundMessage message = MakeMessage(routingKey: queueName);

        // Act — first call; connection is established lazily inside SendBatchAsync
        IReadOnlyList<SendResult> results = await adapter.SendBatchAsync([message], cts.Token);

        // Assert — send succeeded, meaning the connection was established and the broker confirmed
        results.Should().HaveCount(1);
        results[0].IsConfirmed.Should().BeTrue();
        results[0].DeliveryTag.Should().BeGreaterThan(0UL);
    }

    // ── DisposeAsync — graceful disconnect ────────────────────────────────────

    [Fact]
    public async Task DisposeAsync_WhenConnected_DisconnectsGracefully()
    {
        // Arrange
        using CancellationTokenSource cts = new(TimeSpan.FromSeconds(30));
        RabbitMqTransportAdapter adapter = CreateAdapter();

        string queueName = $"test-dispose-{Guid.NewGuid():N}";
        await DeployMinimalTopologyAsync(adapter, queueName, cts.Token);

        // Trigger lazy init so the connection is active
        OutboundMessage message = MakeMessage(routingKey: queueName);
        await adapter.SendBatchAsync([message], cts.Token);

        // Act — dispose should close the connection without throwing
        Func<Task> act = async () => await adapter.DisposeAsync();

        // Assert — no exception means graceful shutdown
        await act.Should().NotThrowAsync();
    }

    // ── SendBatchAsync — exchange resolution ──────────────────────────────────

    [Fact]
    public async Task SendBatchAsync_WithoutExchangeHeaderAndDefaultExchange_ReportsTheMessageAsNotConfirmed()
    {
        // Arrange — no DefaultExchange option and no BW-Exchange header on the message
        using CancellationTokenSource cts = new(TimeSpan.FromSeconds(30));
        await using RabbitMqTransportAdapter adapter = CreateAdapter();

        OutboundMessage message = new(
            routingKey: "test-no-exchange",
            headers: new Dictionary<string, string>(),
            body: Encoding.UTF8.GetBytes("{\"ping\":true}"),
            contentType: "application/json");

        // Act
        IReadOnlyList<SendResult> results = await adapter.SendBatchAsync([message], cts.Token);

        // Assert — only the message is rejected; an exception would fail (and make the bus retry) the whole batch
        results.Should().ContainSingle().Which.IsConfirmed.Should().BeFalse();
    }

    // ── SendBatchAsync — broker nack ──────────────────────────────────────────

    [Fact]
    public async Task SendBatchAsync_WhenAFullQueueRejectsThePublish_ReportsARetryableResultAndLaterSucceeds()
    {
        // Arrange — the queue holds one message and the broker nacks the next one
        using CancellationTokenSource cts = new(TimeSpan.FromSeconds(30));
        await using RabbitMqTransportAdapter adapter = CreateAdapter();
        string queueName = $"test-nack-{Guid.NewGuid():N}";
        RabbitMqTopologyConfigurator configurator = new();
        configurator.DeclareQueue(queueName, arguments: new Dictionary<string, object>
        {
            ["x-max-length"] = 1,
            ["x-overflow"] = "reject-publish",
        });
        await adapter.DeployTopologyAsync(configurator.Build(), cts.Token);

        // Act — fill the queue, get nacked, make room, send the nacked message again
        IReadOnlyList<SendResult> full =
            await adapter.SendBatchAsync([MakeMessage(queueName), MakeMessage(queueName)], cts.Token);

        FlowControlOptions flow = new() { MaxInFlightMessages = 1, InternalQueueCapacity = 10 };
        await foreach (InboundMessage inbound in adapter.ConsumeAsync(queueName, flow, cts.Token))
        {
            await adapter.SettleAsync(SettlementAction.Ack, inbound, cts.Token);
            break;
        }

        IReadOnlyList<SendResult> resent = await adapter.SendBatchAsync([MakeMessage(queueName)], cts.Token);

        // Assert
        full.Select(r => r.IsConfirmed).Should().Equal(true, false);
        full[1].IsRetryable.Should().BeTrue("a full queue can accept the message later");
        resent.Should().ContainSingle().Which.IsConfirmed.Should().BeTrue();
    }

    [Fact]
    public async Task SendBatchUntilRefusedAsync_WhenResumedAfterANack_KeepsThePublishOrder()
    {
        // Arrange — the queue holds one message, so the broker nacks until the consumer makes room
        using CancellationTokenSource cts = new(TimeSpan.FromSeconds(30));
        await using RabbitMqTransportAdapter adapter = CreateAdapter();
        string queueName = $"test-nack-order-{Guid.NewGuid():N}";
        RabbitMqTopologyConfigurator configurator = new();
        configurator.DeclareQueue(queueName, arguments: new Dictionary<string, object>
        {
            ["x-max-length"] = 1,
            ["x-overflow"] = "reject-publish",
        });
        await adapter.DeployTopologyAsync(configurator.Build(), cts.Token);

        List<OutboundMessage> pending = [.. Enumerable.Range(1, 5).Select(i => new OutboundMessage(
            routingKey: queueName,
            headers: new Dictionary<string, string> { ["BW-Exchange"] = "" },
            body: Encoding.UTF8.GetBytes($"{i}"),
            contentType: "application/json"))];

        // Act — nothing is consumed before the first send, so it must be refused at the second message
        IReadOnlyList<SendResult> first =
            await ((IOrderedRetryTransport)adapter).SendBatchUntilRefusedAsync(pending, cts.Token);
        pending.RemoveRange(0, first.Count(r => r.IsConfirmed));

        Task resend = Task.Run(
            async () =>
            {
                while (pending.Count > 0)
                {
                    IReadOnlyList<SendResult> results =
                        await ((IOrderedRetryTransport)adapter).SendBatchUntilRefusedAsync(pending, cts.Token);
                    pending.RemoveRange(0, results.Count(r => r.IsConfirmed));
                }
            },
            cts.Token);

        List<string> received = [];
        FlowControlOptions flow = new() { MaxInFlightMessages = 1, InternalQueueCapacity = 10 };
        await foreach (InboundMessage inbound in adapter.ConsumeAsync(queueName, flow, cts.Token))
        {
            received.Add(Encoding.UTF8.GetString(inbound.Body));
            await adapter.SettleAsync(SettlementAction.Ack, inbound, cts.Token);
            if (received.Count == 5)
                break;
        }

        await resend.WaitAsync(cts.Token);

        // Assert
        first.Select(r => r.IsConfirmed).Should().Equal(true, false, false, false, false);
        received.Should().Equal("1", "2", "3", "4", "5");
    }
}
