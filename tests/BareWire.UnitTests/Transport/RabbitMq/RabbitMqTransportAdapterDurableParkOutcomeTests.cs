#pragma warning disable CA2012 // NSubstitute .Returns() on ValueTask is a known false positive
using System.Buffers;
using System.Collections;
using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using AwesomeAssertions;
using BareWire.Abstractions.Transport;
using BareWire.Transport.RabbitMQ;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;
using RabbitMQ.Client.Exceptions;

namespace BareWire.UnitTests.Transport.RabbitMq;

/// <summary>
/// Characterizes how <c>ParkHeadDurablyAsync</c> maps the broker outcome of the confirmed re-publication onto a
/// <see cref="DurableSettlementResult"/>.
/// </summary>
public sealed class RabbitMqTransportAdapterDurableParkOutcomeTests
{
    // Upper bound for an assertion that must not hang; never a fixed delay.
    private static readonly TimeSpan Guard = TimeSpan.FromSeconds(5);

    private static RabbitMqTransportAdapter CreateAdapter(RabbitMqTransportOptions? options = null)
    {
        options ??= new RabbitMqTransportOptions();
        if (string.IsNullOrEmpty(options.ConnectionString))
        {
            options.ConnectionString = "amqp://guest:guest@rabbit.example:5672/";
        }

        var adapter = new RabbitMqTransportAdapter(options, NullLogger<RabbitMqTransportAdapter>.Instance);
        adapter.CreateConnection = (_, _) => Task.FromException<IConnection>(
            new InvalidOperationException("CreateConnection seam not configured by this test."));
        return adapter;
    }

    private static IConnection CreateOpenConnection()
    {
        IConnection connection = Substitute.For<IConnection>();
        connection.IsOpen.Returns(true);
        connection.Endpoint.Returns(new AmqpTcpEndpoint("localhost", 5672));
        connection.CloseAsync(
                Arg.Any<ushort>(), Arg.Any<string>(), Arg.Any<TimeSpan>(), Arg.Any<bool>(),
                Arg.Any<CancellationToken>())
            .Returns(Task.CompletedTask);
        connection.DisposeAsync().Returns(_ => ValueTask.CompletedTask);
        return connection;
    }

    private static IChannel CreateOpenChannel()
    {
        IChannel channel = Substitute.For<IChannel>();
        channel.IsOpen.Returns(true);
        channel.CloseAsync(Arg.Any<ushort>(), Arg.Any<string>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(Task.CompletedTask);
        channel.DisposeAsync().Returns(_ => ValueTask.CompletedTask);
        channel.BasicPublishAsync(
                Arg.Any<string>(), Arg.Any<string>(), Arg.Any<bool>(), Arg.Any<BasicProperties>(),
                Arg.Any<ReadOnlyMemory<byte>>(), Arg.Any<CancellationToken>())
            .Returns(_ => ValueTask.CompletedTask);
        channel.BasicAckAsync(Arg.Any<ulong>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(_ => ValueTask.CompletedTask);
        return channel;
    }

    private static IChannel CreateFailingConfirmChannel(Exception publishFailure)
    {
        IChannel channel = CreateOpenChannel();
        channel.BasicPublishAsync(
                Arg.Any<string>(), Arg.Any<string>(), Arg.Any<bool>(), Arg.Any<BasicProperties>(),
                Arg.Any<ReadOnlyMemory<byte>>(), Arg.Any<CancellationToken>())
            .Returns(_ => ValueTask.FromException(publishFailure));
        return channel;
    }

    // EnsureConnectedAsync is private; the call is made through reflection, like the neighbouring adapter tests.
    private static Task InvokeEnsureConnectedAsync(RabbitMqTransportAdapter adapter, CancellationToken cancellationToken) =>
        (Task)typeof(RabbitMqTransportAdapter)
            .GetMethod("EnsureConnectedAsync", BindingFlags.NonPublic | BindingFlags.Instance)!
            .Invoke(adapter, [cancellationToken])!;

    private static ConcurrentDictionary<string, IChannel> GetConsumerChannels(RabbitMqTransportAdapter adapter)
    {
        FieldInfo? field = typeof(RabbitMqTransportAdapter)
            .GetField("_activeConsumerChannels", BindingFlags.NonPublic | BindingFlags.Instance);

        field.Should().NotBeNull("_activeConsumerChannels field must exist on RabbitMqTransportAdapter");

        return (ConcurrentDictionary<string, IChannel>)field!.GetValue(adapter)!;
    }

    private static async Task<(RabbitMqTransportAdapter Adapter, IConnection Connection)> CreateConnectedAdapterAsync(
        RabbitMqTransportOptions? options = null)
    {
        RabbitMqTransportAdapter adapter = CreateAdapter(options);
        try
        {
            IConnection connection = CreateOpenConnection();
            adapter.CreateConnection = (_, _) => Task.FromResult(connection);
            await InvokeEnsureConnectedAsync(adapter, CancellationToken.None).WaitAsync(Guard);
            return (adapter, connection);
        }
        catch
        {
            await adapter.DisposeAsync();
            throw;
        }
    }

    private static InboundMessage CreateInboundMessage(string channelId, ulong deliveryTag) =>
        new(
            "m-1",
            new Dictionary<string, string> { ["BW-ConsumerChannelId"] = channelId },
            ReadOnlySequence<byte>.Empty,
            deliveryTag);

    private static Task ReceivedClose(IChannel channel, int count) =>
        channel.Received(count).CloseAsync(
            Arg.Any<ushort>(), Arg.Any<string>(), Arg.Any<bool>(), Arg.Any<CancellationToken>());

    private static async Task<(DurableSettlementResult Result, IChannel Confirm, IChannel Consumer)> ParkAsync(
        Exception publishFailure)
    {
        (RabbitMqTransportAdapter adapter, IConnection connection) = await CreateConnectedAdapterAsync();
        await using RabbitMqTransportAdapter _ = adapter;
        IChannel confirm = CreateFailingConfirmChannel(publishFailure);
        connection.CreateChannelAsync(Arg.Any<CreateChannelOptions?>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(confirm));
        IChannel consumer = CreateOpenChannel();
        GetConsumerChannels(adapter)["ch-1"] = consumer;
        using InboundMessage message = CreateInboundMessage("ch-1", deliveryTag: 42);

        DurableSettlementResult result = await adapter.ParkHeadDurablyAsync(message, "dlx", "dlq").WaitAsync(Guard);
        return (result, confirm, consumer);
    }

    [Fact]
    public async Task ParkHeadDurablyAsync_WhenBrokerReturns_ReturnsUnroutedAndClosesConfirmChannelWithoutAck()
    {
        (DurableSettlementResult result, IChannel confirm, IChannel consumer) =
            await ParkAsync(new PublishException(1UL, isReturn: true));

        result.IsDurablyConfirmed.Should().BeFalse();
        result.FailureReason.Should().Be("message returned unrouted");
        await ReceivedClose(confirm, 1);
        await confirm.Received(1).DisposeAsync();
        await consumer.DidNotReceive().BasicAckAsync(Arg.Any<ulong>(), Arg.Any<bool>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ParkHeadDurablyAsync_WhenBrokerNacks_ReturnsPublishNackWithoutAck()
    {
        (DurableSettlementResult result, _, IChannel consumer) =
            await ParkAsync(new PublishException(1UL, isReturn: false));

        result.IsDurablyConfirmed.Should().BeFalse();
        result.FailureReason.Should().Be("publish nack");
        await consumer.DidNotReceive().BasicAckAsync(Arg.Any<ulong>(), Arg.Any<bool>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ParkHeadDurablyAsync_WhenConfirmChannelClosed_ReturnsPublishNackWithoutAck()
    {
        (DurableSettlementResult result, _, IChannel consumer) = await ParkAsync(
            new AlreadyClosedException(new ShutdownEventArgs(ShutdownInitiator.Peer, 320, "closed")));

        result.IsDurablyConfirmed.Should().BeFalse();
        result.FailureReason.Should().Be("publish nack");
        await consumer.DidNotReceive().BasicAckAsync(Arg.Any<ulong>(), Arg.Any<bool>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ParkHeadDurablyAsync_WhenHeaderMappingFails_ReturnsPublishNackAndClosesConfirmChannel()
    {
        // Arrange
        (RabbitMqTransportAdapter adapter, IConnection connection) = await CreateConnectedAdapterAsync();
        await using RabbitMqTransportAdapter _ = adapter;
        IChannel confirm = CreateOpenChannel();
        connection.CreateChannelAsync(Arg.Any<CreateChannelOptions?>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(confirm));
        IChannel consumer = CreateOpenChannel();
        GetConsumerChannels(adapter)["ch-1"] = consumer;
        using var message = new InboundMessage(
            "m-1", new ThrowingEnumerationHeaders("ch-1"), ReadOnlySequence<byte>.Empty, deliveryTag: 42);

        // Act
        DurableSettlementResult result = await adapter.ParkHeadDurablyAsync(message, "dlx", "dlq").WaitAsync(Guard);

        // Assert
        result.IsDurablyConfirmed.Should().BeFalse();
        result.FailureReason.Should().Be("publish nack");
        await ReceivedClose(confirm, 1);
        await confirm.Received(1).DisposeAsync();
        await confirm.DidNotReceive().BasicPublishAsync(
            Arg.Any<string>(), Arg.Any<string>(), Arg.Any<bool>(), Arg.Any<BasicProperties>(),
            Arg.Any<ReadOnlyMemory<byte>>(), Arg.Any<CancellationToken>());
        await consumer.DidNotReceive().BasicAckAsync(Arg.Any<ulong>(), Arg.Any<bool>(), Arg.Any<CancellationToken>());
    }

    // Resolves the consumer channel id like a plain dictionary but fails when the header mapper enumerates it.
    private sealed class ThrowingEnumerationHeaders(string channelId) : IReadOnlyDictionary<string, string>
    {
        private const string ChannelIdKey = "BW-ConsumerChannelId";

        public string this[string key] =>
            key == ChannelIdKey ? channelId : throw new KeyNotFoundException(key);

        public IEnumerable<string> Keys => [ChannelIdKey];

        public IEnumerable<string> Values => [channelId];

        public int Count => 1;

        public bool ContainsKey(string key) => key == ChannelIdKey;

        public bool TryGetValue(string key, [MaybeNullWhen(false)] out string value)
        {
            if (key == ChannelIdKey)
            {
                value = channelId;
                return true;
            }

            value = null;
            return false;
        }

        public IEnumerator<KeyValuePair<string, string>> GetEnumerator() =>
            throw new InvalidOperationException("header enumeration failed");

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }
}
