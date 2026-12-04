#pragma warning disable CA2012 // NSubstitute .Returns() on ValueTask is a known false positive
using System.Buffers;
using System.Collections.Concurrent;
using System.Reflection;
using AwesomeAssertions;
using BareWire.Abstractions.Transport;
using BareWire.Transport.RabbitMQ;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using RabbitMQ.Client;

namespace BareWire.UnitTests.Transport.RabbitMq;

/// <summary>
/// Characterizes the confirm timeout of <c>ParkHeadDurablyAsync</c>: a confirm that never arrives is abandoned after
/// the internal 30 s bound and the head stays unacknowledged.
/// </summary>
public sealed class RabbitMqTransportAdapterDurableParkConfirmTimeoutTests
{
    // Upper bound for an assertion that must not hang; never a fixed delay.
    private static readonly TimeSpan Guard = TimeSpan.FromSeconds(5);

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
        channel.BasicAckAsync(Arg.Any<ulong>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(_ => ValueTask.CompletedTask);
        return channel;
    }

    // A confirm channel whose publish waits until the token handed to it is cancelled.
    private static (IChannel Channel, TaskCompletionSource PublishStarted) CreateHangingConfirmChannel()
    {
        var publishStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        IChannel channel = CreateOpenChannel();
        channel.BasicPublishAsync(
                Arg.Any<string>(), Arg.Any<string>(), Arg.Any<bool>(), Arg.Any<BasicProperties>(),
                Arg.Any<ReadOnlyMemory<byte>>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                CancellationToken token = call.Arg<CancellationToken>();
                publishStarted.TrySetResult();
                var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                token.Register(() => cancelled.TrySetCanceled(token));
                return new ValueTask(cancelled.Task);
            });
        return (channel, publishStarted);
    }

    private static Task InvokeEnsureConnectedAsync(RabbitMqTransportAdapter adapter) =>
        (Task)typeof(RabbitMqTransportAdapter)
            .GetMethod("EnsureConnectedAsync", BindingFlags.NonPublic | BindingFlags.Instance)!
            .Invoke(adapter, [CancellationToken.None])!;

    private static ConcurrentDictionary<string, IChannel> GetConsumerChannels(RabbitMqTransportAdapter adapter) =>
        (ConcurrentDictionary<string, IChannel>)typeof(RabbitMqTransportAdapter)
            .GetField("_activeConsumerChannels", BindingFlags.NonPublic | BindingFlags.Instance)!
            .GetValue(adapter)!;

    private static async Task<(RabbitMqTransportAdapter Adapter, IChannel Consumer, InboundMessage Message,
        TaskCompletionSource PublishStarted)> ArrangeAsync(FakeTimeProvider time)
    {
        var options = new RabbitMqTransportOptions
        {
            ConnectionString = "amqp://guest:guest@rabbit.example:5672/",
        };
        var adapter = new RabbitMqTransportAdapter(
            options, NullLogger<RabbitMqTransportAdapter>.Instance, timeProvider: time);
        IConnection connection = CreateOpenConnection();
        adapter.CreateConnection = (_, _) => Task.FromResult(connection);
        await InvokeEnsureConnectedAsync(adapter).WaitAsync(Guard);

        (IChannel confirm, TaskCompletionSource publishStarted) = CreateHangingConfirmChannel();
        connection.CreateChannelAsync(Arg.Any<CreateChannelOptions?>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(confirm));
        IChannel consumer = CreateOpenChannel();
        GetConsumerChannels(adapter)["ch-1"] = consumer;
        var message = new InboundMessage(
            "m-1",
            new Dictionary<string, string> { ["BW-ConsumerChannelId"] = "ch-1" },
            ReadOnlySequence<byte>.Empty,
            deliveryTag: 42);
        return (adapter, consumer, message, publishStarted);
    }

    [Fact]
    public async Task ParkHeadDurablyAsync_WhenConfirmNeverArrivesWithin30Seconds_ReturnsPublishNackWithoutAck()
    {
        // Arrange
        var time = new FakeTimeProvider();
        (RabbitMqTransportAdapter adapter, IChannel consumer, InboundMessage message, TaskCompletionSource started) =
            await ArrangeAsync(time);
        await using RabbitMqTransportAdapter _ = adapter;
        using InboundMessage __ = message;

        Task<DurableSettlementResult> park = adapter.ParkHeadDurablyAsync(message, "dlx", "dlq");
        await started.Task.WaitAsync(Guard);

        // Act
        time.Advance(TimeSpan.FromSeconds(30));
        DurableSettlementResult result = await park.WaitAsync(Guard);

        // Assert
        result.IsDurablyConfirmed.Should().BeFalse();
        result.FailureReason.Should().Be("publish nack");
        await consumer.DidNotReceive().BasicAckAsync(Arg.Any<ulong>(), Arg.Any<bool>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ParkHeadDurablyAsync_WhenConfirmPendingBefore30Seconds_StaysInProgress()
    {
        // Arrange
        var time = new FakeTimeProvider();
        (RabbitMqTransportAdapter adapter, IChannel consumer, InboundMessage message, TaskCompletionSource started) =
            await ArrangeAsync(time);
        await using RabbitMqTransportAdapter _ = adapter;
        using InboundMessage __ = message;

        Task<DurableSettlementResult> park = adapter.ParkHeadDurablyAsync(message, "dlx", "dlq");
        await started.Task.WaitAsync(Guard);

        // Act
        time.Advance(TimeSpan.FromSeconds(29));
        await Task.Yield();

        // Assert
        park.IsCompleted.Should().BeFalse();
        await consumer.DidNotReceive().BasicAckAsync(Arg.Any<ulong>(), Arg.Any<bool>(), Arg.Any<CancellationToken>());

        // Cleanup: let the bound elapse so the park finishes.
        time.Advance(TimeSpan.FromSeconds(1));
        DurableSettlementResult result = await park.WaitAsync(Guard);
        result.IsDurablyConfirmed.Should().BeFalse();
    }
}
