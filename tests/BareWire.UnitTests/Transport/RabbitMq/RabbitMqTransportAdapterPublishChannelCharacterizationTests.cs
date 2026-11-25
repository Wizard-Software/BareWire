#pragma warning disable CA2012 // NSubstitute .Returns() on ValueTask is a known false positive
using System.Buffers;
using System.Collections.Concurrent;
using System.Reflection;
using AwesomeAssertions;
using BareWire.Abstractions.Exceptions;
using BareWire.Abstractions.Transport;
using BareWire.Transport.RabbitMQ;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using RabbitMQ.Client;

namespace BareWire.UnitTests.Transport.RabbitMq;

/// <summary>
/// Characterizes the channels the adapter opens for publishing: the batch channel of <c>SendBatchAsync</c> and the
/// ephemeral confirm channel of <c>ParkHeadDurablyAsync</c>.
/// </summary>
public sealed class RabbitMqTransportAdapterPublishChannelCharacterizationTests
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

    private static OutboundMessage CreateOutboundMessage() =>
        new(
            "rk",
            new Dictionary<string, string> { ["BW-Exchange"] = "ex" },
            new byte[] { 1, 2, 3 },
            "application/json");

    private static InboundMessage CreateInboundMessage(string channelId, ulong deliveryTag) =>
        new(
            "m-1",
            new Dictionary<string, string> { ["BW-ConsumerChannelId"] = channelId },
            ReadOnlySequence<byte>.Empty,
            deliveryTag);

    private static Task ReceivedClose(IChannel channel, int count) =>
        channel.Received(count).CloseAsync(
            Arg.Any<ushort>(), Arg.Any<string>(), Arg.Any<bool>(), Arg.Any<CancellationToken>());

    [Fact]
    public async Task SendBatchAsync_Always_CreatesChannelWithPublisherConfirmationsAndTracking()
    {
        // Arrange
        (RabbitMqTransportAdapter adapter, IConnection connection) = await CreateConnectedAdapterAsync();
        await using RabbitMqTransportAdapter _ = adapter;
        IChannel channel = CreateOpenChannel();
        CreateChannelOptions? captured = null;
        connection.CreateChannelAsync(Arg.Do<CreateChannelOptions?>(o => captured = o), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(channel));

        // Act
        await adapter.SendBatchAsync([CreateOutboundMessage()]).WaitAsync(Guard);

        // Assert
        captured.Should().NotBeNull();
        captured!.PublisherConfirmationsEnabled.Should().BeTrue();
        captured.PublisherConfirmationTrackingEnabled.Should().BeTrue();
    }

    [Fact]
    public async Task SendBatchAsync_WhenBatchSucceeds_ClosesAndDisposesChannel()
    {
        // Arrange
        (RabbitMqTransportAdapter adapter, IConnection connection) = await CreateConnectedAdapterAsync();
        await using RabbitMqTransportAdapter _ = adapter;
        IChannel channel = CreateOpenChannel();
        connection.CreateChannelAsync(Arg.Any<CreateChannelOptions?>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(channel));

        // Act
        IReadOnlyList<SendResult> results = await adapter.SendBatchAsync([CreateOutboundMessage()]).WaitAsync(Guard);

        // Assert
        results.Should().ContainSingle().Which.IsConfirmed.Should().BeTrue();
        await ReceivedClose(channel, 1);
        await channel.Received(1).DisposeAsync();
    }

    [Fact]
    public async Task SendBatchAsync_WhenCalledTwice_CreatesNewChannelPerBatch()
    {
        // Arrange
        (RabbitMqTransportAdapter adapter, IConnection connection) = await CreateConnectedAdapterAsync();
        await using RabbitMqTransportAdapter _ = adapter;
        IChannel first = CreateOpenChannel();
        IChannel second = CreateOpenChannel();
        var channels = new Queue<IChannel>([first, second]);
        var created = new List<IChannel>();
        connection.CreateChannelAsync(Arg.Any<CreateChannelOptions?>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                IChannel next = channels.Dequeue();
                created.Add(next);
                return Task.FromResult(next);
            });

        // Act
        await adapter.SendBatchAsync([CreateOutboundMessage()]).WaitAsync(Guard);
        await adapter.SendBatchAsync([CreateOutboundMessage()]).WaitAsync(Guard);

        // Assert
        created.Should().HaveCount(2);
        ReferenceEquals(created[0], created[1]).Should().BeFalse();
        await ReceivedClose(first, 1);
        await ReceivedClose(second, 1);
    }

    [Fact]
    public async Task SendBatchAsync_WithEmptyBatch_StillCreatesAndClosesChannel()
    {
        // Arrange
        (RabbitMqTransportAdapter adapter, IConnection connection) = await CreateConnectedAdapterAsync();
        await using RabbitMqTransportAdapter _ = adapter;
        IChannel channel = CreateOpenChannel();
        connection.CreateChannelAsync(Arg.Any<CreateChannelOptions?>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(channel));

        // Act
        IReadOnlyList<SendResult> results = await adapter.SendBatchAsync([]).WaitAsync(Guard);

        // Assert
        results.Should().BeEmpty();
        await connection.Received(1).CreateChannelAsync(Arg.Any<CreateChannelOptions?>(), Arg.Any<CancellationToken>());
        await ReceivedClose(channel, 1);
        await channel.Received(1).DisposeAsync();
    }

    [Fact]
    public async Task SendBatchAsync_WhenPublishThrowsNonPublishException_WrapsAndStillClosesAndDisposesChannel()
    {
        // Arrange
        (RabbitMqTransportAdapter adapter, IConnection connection) = await CreateConnectedAdapterAsync();
        await using RabbitMqTransportAdapter _ = adapter;
        IChannel channel = CreateOpenChannel();
        channel.BasicPublishAsync(
                Arg.Any<string>(), Arg.Any<string>(), Arg.Any<bool>(), Arg.Any<BasicProperties>(),
                Arg.Any<ReadOnlyMemory<byte>>(), Arg.Any<CancellationToken>())
            .Returns(_ => ValueTask.FromException(new InvalidOperationException("publish failed")));
        connection.CreateChannelAsync(Arg.Any<CreateChannelOptions?>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(channel));

        // Act
        Func<Task> send = () => adapter.SendBatchAsync([CreateOutboundMessage()]).WaitAsync(Guard);

        // Assert
        await send.Should().ThrowAsync<BareWireTransportException>();
        await ReceivedClose(channel, 1);
        await channel.Received(1).DisposeAsync();
    }

    [Fact]
    public async Task SendBatchAsync_WhenChannelCloseThrows_StillDisposesChannelAndReturnsResults()
    {
        // Arrange
        (RabbitMqTransportAdapter adapter, IConnection connection) = await CreateConnectedAdapterAsync();
        await using RabbitMqTransportAdapter _ = adapter;
        IChannel channel = CreateOpenChannel();
        channel.CloseAsync(Arg.Any<ushort>(), Arg.Any<string>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromException(new InvalidOperationException("close failed")));
        connection.CreateChannelAsync(Arg.Any<CreateChannelOptions?>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(channel));

        // Act
        IReadOnlyList<SendResult> results = await adapter.SendBatchAsync([CreateOutboundMessage()]).WaitAsync(Guard);

        // Assert
        results.Should().ContainSingle().Which.IsConfirmed.Should().BeTrue();
        await channel.Received(1).DisposeAsync();
    }

    [Fact]
    public async Task SendBatchAsync_WhenCreateChannelThrows_PropagatesExceptionUnwrapped()
    {
        // Arrange
        (RabbitMqTransportAdapter adapter, IConnection connection) = await CreateConnectedAdapterAsync();
        await using RabbitMqTransportAdapter _ = adapter;
        connection.CreateChannelAsync(Arg.Any<CreateChannelOptions?>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromException<IChannel>(new InvalidOperationException("no channel")));

        // Act
        Func<Task> send = () => adapter.SendBatchAsync([CreateOutboundMessage()]).WaitAsync(Guard);

        // Assert
        // Characterization: current behavior, not the target contract. The channel is created outside the try
        // block, so the failure is not wrapped in BareWireTransportException.
        await send.Should().ThrowExactlyAsync<InvalidOperationException>();
    }

    [Fact]
    public async Task SendBatchAsync_WithGuaranteedRoutingDisabled_PublishesNonMandatory()
    {
        // Arrange
        (RabbitMqTransportAdapter adapter, IConnection connection) = await CreateConnectedAdapterAsync();
        await using RabbitMqTransportAdapter _ = adapter;
        IChannel channel = CreateOpenChannel();
        connection.CreateChannelAsync(Arg.Any<CreateChannelOptions?>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(channel));

        // Act
        await adapter.SendBatchAsync([CreateOutboundMessage()]).WaitAsync(Guard);

        // Assert
        await channel.Received(1).BasicPublishAsync(
            "ex", "rk", false, Arg.Any<BasicProperties>(), Arg.Any<ReadOnlyMemory<byte>>(),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task SendBatchAsync_WithGuaranteedRoutingEnabled_PublishesMandatory()
    {
        // Arrange
        (RabbitMqTransportAdapter adapter, IConnection connection) = await CreateConnectedAdapterAsync(
            new RabbitMqTransportOptions { GuaranteedRouting = true });
        await using RabbitMqTransportAdapter _ = adapter;
        IChannel channel = CreateOpenChannel();
        connection.CreateChannelAsync(Arg.Any<CreateChannelOptions?>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(channel));

        // Act
        await adapter.SendBatchAsync([CreateOutboundMessage()]).WaitAsync(Guard);

        // Assert
        await channel.Received(1).BasicPublishAsync(
            "ex", "rk", true, Arg.Any<BasicProperties>(), Arg.Any<ReadOnlyMemory<byte>>(),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ParkHeadDurablyAsync_WhenPublishConfirmed_UsesConfirmChannelThenAcksConsumerChannel()
    {
        // Arrange
        (RabbitMqTransportAdapter adapter, IConnection connection) = await CreateConnectedAdapterAsync();
        await using RabbitMqTransportAdapter _ = adapter;
        IChannel confirm = CreateOpenChannel();
        CreateChannelOptions? captured = null;
        connection.CreateChannelAsync(Arg.Do<CreateChannelOptions?>(o => captured = o), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(confirm));
        IChannel consumer = CreateOpenChannel();
        GetConsumerChannels(adapter)["ch-1"] = consumer;
        using InboundMessage message = CreateInboundMessage("ch-1", deliveryTag: 42);

        // Act
        DurableSettlementResult result = await adapter.ParkHeadDurablyAsync(message, "dlx", "dlq").WaitAsync(Guard);

        // Assert
        result.IsDurablyConfirmed.Should().BeTrue();
        result.FailureReason.Should().BeNull();
        captured.Should().NotBeNull();
        captured!.PublisherConfirmationsEnabled.Should().BeTrue();
        captured.PublisherConfirmationTrackingEnabled.Should().BeTrue();
        Received.InOrder(() =>
        {
            confirm.BasicPublishAsync(
                "dlx", "dlq", true, Arg.Any<BasicProperties>(), Arg.Any<ReadOnlyMemory<byte>>(),
                Arg.Any<CancellationToken>());
            confirm.CloseAsync(Arg.Any<ushort>(), Arg.Any<string>(), Arg.Any<bool>(), Arg.Any<CancellationToken>());
            confirm.DisposeAsync();
            consumer.BasicAckAsync(42UL, false, Arg.Any<CancellationToken>());
        });
        consumer.ReceivedCalls()
            .Where(c => c.GetMethodInfo().Name == "BasicPublishAsync")
            .Should().BeEmpty();
    }

    [Fact]
    public async Task ParkHeadDurablyAsync_WhenCreateChannelThrows_ReturnsChannelUnavailableWithoutAck()
    {
        // Arrange
        (RabbitMqTransportAdapter adapter, IConnection connection) = await CreateConnectedAdapterAsync();
        await using RabbitMqTransportAdapter _ = adapter;
        connection.CreateChannelAsync(Arg.Any<CreateChannelOptions?>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromException<IChannel>(new InvalidOperationException("channel max reached")));
        IChannel consumer = CreateOpenChannel();
        GetConsumerChannels(adapter)["ch-1"] = consumer;
        using InboundMessage message = CreateInboundMessage("ch-1", deliveryTag: 42);

        // Act
        DurableSettlementResult result = await adapter.ParkHeadDurablyAsync(message, "dlx", "dlq").WaitAsync(Guard);

        // Assert
        result.IsDurablyConfirmed.Should().BeFalse();
        result.FailureReason.Should().Be("channel unavailable");
        await consumer.DidNotReceive().BasicAckAsync(Arg.Any<ulong>(), Arg.Any<bool>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ParkHeadDurablyAsync_WhenNeverConnected_ReturnsChannelUnavailableWithoutCallingFactory()
    {
        // Arrange — EnsureConnectedAsync is never called, so the connection field stays null.
        await using RabbitMqTransportAdapter adapter = CreateAdapter();
        int factoryCalls = 0;
        adapter.CreateConnection = (_, _) =>
        {
            Interlocked.Increment(ref factoryCalls);
            return Task.FromException<IConnection>(new InvalidOperationException("must not be called"));
        };
        IChannel consumer = CreateOpenChannel();
        GetConsumerChannels(adapter)["ch-1"] = consumer;
        using InboundMessage message = CreateInboundMessage("ch-1", deliveryTag: 42);

        // Act
        DurableSettlementResult result = await adapter.ParkHeadDurablyAsync(message, "dlx", "dlq").WaitAsync(Guard);

        // Assert
        // Characterization: current behavior, not the target contract. Parking does not connect on its own; the
        // missing connection surfaces as a failed settlement.
        result.IsDurablyConfirmed.Should().BeFalse();
        result.FailureReason.Should().Be("channel unavailable");
        Volatile.Read(ref factoryCalls).Should().Be(0);
        await consumer.DidNotReceive().BasicAckAsync(Arg.Any<ulong>(), Arg.Any<bool>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ParkHeadDurablyAsync_WhenPublishFails_PublishesMandatoryToDlxAndClosesConfirmChannelWithoutAck()
    {
        // Arrange
        (RabbitMqTransportAdapter adapter, IConnection connection) = await CreateConnectedAdapterAsync();
        await using RabbitMqTransportAdapter _ = adapter;
        IChannel confirm = CreateOpenChannel();
        confirm.BasicPublishAsync(
                Arg.Any<string>(), Arg.Any<string>(), Arg.Any<bool>(), Arg.Any<BasicProperties>(),
                Arg.Any<ReadOnlyMemory<byte>>(), Arg.Any<CancellationToken>())
            .Returns(_ => ValueTask.FromException(new InvalidOperationException("publish failed")));
        connection.CreateChannelAsync(Arg.Any<CreateChannelOptions?>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(confirm));
        IChannel consumer = CreateOpenChannel();
        GetConsumerChannels(adapter)["ch-1"] = consumer;
        using InboundMessage message = CreateInboundMessage("ch-1", deliveryTag: 42);

        // Act
        DurableSettlementResult result = await adapter.ParkHeadDurablyAsync(message, "dlx", "dlq").WaitAsync(Guard);

        // Assert
        result.IsDurablyConfirmed.Should().BeFalse();
        result.FailureReason.Should().Be("publish nack");
        await confirm.Received(1).BasicPublishAsync(
            "dlx", "dlq", true, Arg.Any<BasicProperties>(), Arg.Any<ReadOnlyMemory<byte>>(),
            Arg.Any<CancellationToken>());
        await ReceivedClose(confirm, 1);
        await confirm.Received(1).DisposeAsync();
        await consumer.DidNotReceive().BasicAckAsync(Arg.Any<ulong>(), Arg.Any<bool>(), Arg.Any<CancellationToken>());
    }
}
