#pragma warning disable CA2012 // NSubstitute .Returns() on ValueTask is a known false positive
using System.Collections.Concurrent;
using AwesomeAssertions;
using BareWire.Abstractions;
using BareWire.Abstractions.Exceptions;
using BareWire.Abstractions.Routing;
using BareWire.Abstractions.Serialization;
using BareWire.Abstractions.Transport;
using BareWire.Bus;
using BareWire.FlowControl;
using BareWire.Pipeline;
using BareWire.Routing;
using BareWire.Serialization;
using BareWire.Transport.RabbitMQ;
using BareWire.UnitTests.Transport.InMemory;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using RabbitMQ.Client;

namespace BareWire.UnitTests.Transport.RabbitMq;

/// <summary>
/// A message without any exchange (no <c>BW-Exchange</c> header, no mapping, no <c>DefaultExchange</c>): a typed
/// publish fails at the call site and names the message type; on the paths that reach the adapter only that message
/// is rejected, never its batch.
/// </summary>
public sealed class RabbitMqMissingExchangeTests
{
    // Upper bound for an assertion that must not hang; never a fixed delay.
    private static readonly TimeSpan Guard = TimeSpan.FromSeconds(10);

    public sealed record MappedEvent(string Value);

    public sealed record UnmappedEvent(string Value);

    // ── Typed publish: fails at the call site ─────────────────────────────────

    [Fact]
    public async Task PublishAsync_WhenNoExchangeResolves_ThrowsConfigurationExceptionNamingTheMessageType()
    {
        // Arrange
        await using Fixture fixture = new();

        // Act
        Func<Task> act = () => fixture.Bus.PublishAsync(new UnmappedEvent("a"), TestContext.Current.CancellationToken);

        // Assert
        BareWireConfigurationException error = (await act.Should().ThrowAsync<BareWireConfigurationException>()).Which;
        error.OptionName.Should().Be("Exchange");
        error.Message.Should().Contain(typeof(UnmappedEvent).FullName!);
        error.Message.Should().Contain("MapExchange<UnmappedEvent>");
        error.Message.Should().Contain("DefaultExchange");
        error.Message.Should().Contain("BW-Exchange");
    }

    [Fact]
    public async Task PublishAsync_WhenNoExchangeResolves_DoesNotStoreTheMessageInTheOutbox()
    {
        // Arrange — a capturing interceptor is what the transactional outbox registers.
        IOutboundMessageInterceptor outbox = Substitute.For<IOutboundMessageInterceptor>();
        outbox.IsCapturing.Returns(true);
        await using Fixture fixture = new(interceptor: outbox);

        // Act
        Func<Task> act = () => fixture.Bus.PublishAsync(new UnmappedEvent("a"), TestContext.Current.CancellationToken);

        // Assert
        await act.Should().ThrowAsync<BareWireConfigurationException>();
        outbox.ReceivedCalls()
            .Where(call => call.GetMethodInfo().Name != "get_" + nameof(IOutboundMessageInterceptor.IsCapturing))
            .Should().BeEmpty();
    }

    [Fact]
    public async Task PublishAsync_WithDefaultExchange_PublishesAnUnmappedType()
    {
        // Arrange
        await using Fixture fixture = new(defaultExchange: "fallback");

        // Act
        await fixture.Bus.PublishAsync(new UnmappedEvent("a"), TestContext.Current.CancellationToken);
        fixture.Bus.StartPublishing();

        // Assert
        (await fixture.WaitForPublishedAsync(1)).Should().ContainSingle().Which.Exchange.Should().Be("fallback");
    }

    [Theory]
    [InlineData("explicit")]
    [InlineData("")]
    public async Task PublishAsync_WithExchangeHeader_PublishesAnUnmappedType(string exchange)
    {
        // Arrange — an empty header is a deliberate choice of the AMQP default exchange.
        await using Fixture fixture = new();

        // Act
        await fixture.Bus.PublishAsync(
            new UnmappedEvent("a"),
            new Dictionary<string, string> { ["BW-Exchange"] = exchange },
            TestContext.Current.CancellationToken);
        fixture.Bus.StartPublishing();

        // Assert
        (await fixture.WaitForPublishedAsync(1)).Should().ContainSingle().Which.Exchange.Should().Be(exchange);
    }

    // ── Untyped paths: only the message itself is rejected ────────────────────

    [Fact]
    public async Task PublishRawAsync_WhenNoExchangeResolves_DeliversTheRestOfTheBatchOnceWithoutRetry()
    {
        // Arrange — everything is queued before the publisher loop starts, so it goes out as one batch.
        await using Fixture fixture = new();
        CancellationToken ct = TestContext.Current.CancellationToken;
        await fixture.Bus.PublishAsync(new MappedEvent("1"), Fixture.WithId(1), ct);
        await fixture.Bus.PublishRawAsync(new byte[] { 1 }, "application/json", ct);
        await fixture.Bus.PublishAsync(new MappedEvent("2"), Fixture.WithId(2), ct);

        // Act — the disposal drains the loop, so every retry would have happened before the assertion.
        fixture.Bus.StartPublishing();
        await fixture.WaitForPublishedAsync(2);
        await fixture.Bus.DisposeAsync();

        // Assert
        fixture.Published.Select(p => p.MessageId).Should()
            .Equal(Fixture.WithId(1)["message-id"], Fixture.WithId(2)["message-id"]);
        fixture.BusLog.Entries.Should().NotContain(e => e.Level == LogLevel.Warning, "nothing was retried");
        fixture.BusLog.Entries.Should().ContainSingle(e => e.Level == LogLevel.Error)
            .Which.Message.Should().Contain("1 message(s)", "only the message without an exchange is lost");
    }

    [Fact]
    public async Task SendBatchAsync_WhenOneMessageHasNoExchange_RejectsOnlyThatMessage()
    {
        // Arrange
        await using Fixture fixture = new();

        // Act
        IReadOnlyList<SendResult> results = await fixture.Adapter.SendBatchAsync(
            [
                Outbound("first", new() { ["BW-Exchange"] = "ex" }),
                Outbound("Contracts.OrderCreated", new() { ["BW-MessageType"] = "OrderCreated" }),
                Outbound("third", new() { ["BW-Exchange"] = "ex" }),
            ],
            TestContext.Current.CancellationToken).WaitAsync(Guard, TestContext.Current.CancellationToken);

        // Assert
        results.Select(r => r.IsConfirmed).Should().Equal(true, false, true);
        fixture.Published.Select(p => p.RoutingKey).Should().Equal("first", "third");
        string error = fixture.AdapterLog.Entries.Should().ContainSingle(e => e.Level == LogLevel.Error).Which.Message;
        error.Should().Contain("'OrderCreated'").And.Contain("'Contracts.OrderCreated'");
    }

    [Fact]
    public async Task SendBatchAsync_WhenTheRejectedMessageHasNoType_LogsItAsUnknown()
    {
        // Arrange
        await using Fixture fixture = new();

        // Act
        IReadOnlyList<SendResult> results = await fixture.Adapter.SendBatchAsync(
            [Outbound("some.key", [])],
            TestContext.Current.CancellationToken).WaitAsync(Guard, TestContext.Current.CancellationToken);

        // Assert
        results.Should().ContainSingle().Which.IsConfirmed.Should().BeFalse();
        string error = fixture.AdapterLog.Entries.Should().ContainSingle(e => e.Level == LogLevel.Error).Which.Message;
        error.Should().Contain("'unknown'").And.Contain("'some.key'");
    }

    private static OutboundMessage Outbound(string routingKey, Dictionary<string, string> headers) =>
        new(routingKey, headers, new byte[] { 1 }, "application/json");

    private sealed record Publication(string Exchange, string RoutingKey, string? MessageId);

    // A real bus on the real adapter; only the broker connection is faked. MappedEvent is mapped to "ex".
    private sealed class Fixture : IAsyncDisposable
    {
        private readonly ConcurrentQueue<Publication> _published = new();

        public Fixture(string defaultExchange = "", IOutboundMessageInterceptor? interceptor = null)
        {
            IChannel channel = Substitute.For<IChannel>();
            channel.IsOpen.Returns(true);
            channel.BasicPublishAsync(
                    Arg.Any<string>(), Arg.Any<string>(), Arg.Any<bool>(), Arg.Any<BasicProperties>(),
                    Arg.Any<ReadOnlyMemory<byte>>(), Arg.Any<CancellationToken>())
                .Returns(call =>
                {
                    _published.Enqueue(new Publication(
                        call.ArgAt<string>(0), call.ArgAt<string>(1), call.ArgAt<BasicProperties>(3).MessageId));
                    return ValueTask.CompletedTask;
                });

            IConnection connection = Substitute.For<IConnection>();
            connection.IsOpen.Returns(true);
            connection.Endpoint.Returns(new AmqpTcpEndpoint("localhost", 5672));
            connection.CreateChannelAsync(Arg.Any<CreateChannelOptions?>(), Arg.Any<CancellationToken>())
                .Returns(Task.FromResult(channel));

            Adapter = new RabbitMqTransportAdapter(
                new RabbitMqTransportOptions
                {
                    ConnectionString = "amqp://guest:guest@rabbit.example:5672/",
                    DefaultExchange = defaultExchange,
                },
                AdapterLog)
            {
                CreateConnection = (_, _) => Task.FromResult(connection),
            };

            IMessageSerializer serializer = Substitute.For<IMessageSerializer>();
            serializer.ContentType.Returns("application/json");

            Bus = new BareWireBus(
                Adapter,
                new DefaultSerializerResolver(serializer),
                new MessagePipeline(
                    new MiddlewareChain([]),
                    Substitute.For<IDeserializerResolver>(),
                    NullLogger<MessagePipeline>.Instance,
                    new NullInstrumentation()),
                new FlowController(NullLogger<FlowController>.Instance),
                new PublishFlowControlOptions(),
                BusLog,
                new NullInstrumentation(),
                exchangeResolver: new ExchangeResolver(
                    new Dictionary<Type, string> { [typeof(MappedEvent)] = "ex" }),
                publisherRetryInitialDelay: TimeSpan.FromMilliseconds(1),
                outboundInterceptor: interceptor);
        }

        public BareWireBus Bus { get; }

        public RabbitMqTransportAdapter Adapter { get; }

        public CapturingLogger<BareWireBus> BusLog { get; } = new();

        public CapturingLogger<RabbitMqTransportAdapter> AdapterLog { get; } = new();

        public Publication[] Published => [.. _published];

        public static Dictionary<string, string> WithId(int id) =>
            new() { ["message-id"] = new Guid(id, 0, 0, new byte[8]).ToString() };

        public async Task<Publication[]> WaitForPublishedAsync(int count)
        {
            using var timeout = new CancellationTokenSource(Guard);
            while (_published.Count < count)
            {
                await Task.Delay(5, timeout.Token);
            }

            return Published;
        }

        public async ValueTask DisposeAsync()
        {
            await Bus.DisposeAsync();
            await Adapter.DisposeAsync();
        }
    }
}
