#pragma warning disable CA2012 // NSubstitute .Returns()/Received on ValueTask is a known false positive
using AwesomeAssertions;
using BareWire.Abstractions;
using BareWire.Abstractions.Transport;
using BareWire.Transport.RabbitMQ;
using BareWire.Transport.RabbitMQ.Internal;
using System.Collections.Concurrent;
using System.Reflection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;
using RabbitMQ.Client.Exceptions;

namespace BareWire.UnitTests.Transport.RabbitMq;

/// <summary>
/// A publish connection the broker blocks (<c>connection.blocked</c>, resource alarm) is flow control, not a failure:
/// <see cref="RabbitMqTransportAdapter.SendBatchAsync"/> waits for the unblock instead of failing the batch.
/// </summary>
public sealed class RabbitMqTransportAdapterPublishBlockTests
{
    private const string PublishName = "BareWire-publish";

    // Upper bound for an assertion that must not hang; never a fixed delay.
    private static readonly TimeSpan Guard = TimeSpan.FromSeconds(5);

    // Time given to a send that must stay pending. A negative check can only be bounded by time; the positive
    // checks that follow it prove the send was waiting rather than lost.
    private static readonly TimeSpan SettleTime = TimeSpan.FromMilliseconds(200);

    private sealed class Harness : IAsyncDisposable
    {
        internal required RabbitMqTransportAdapter Adapter { get; init; }

        internal required IConnection Publish { get; init; }

        internal required IChannel Channel { get; init; }

        internal required CapturingLogger Logger { get; init; }

        public ValueTask DisposeAsync() => Adapter.DisposeAsync();

        internal void RaiseBlocked(string reason) =>
            Publish.ConnectionBlockedAsync += Raise.Event<AsyncEventHandler<ConnectionBlockedEventArgs>>(
                Publish, new ConnectionBlockedEventArgs(reason));

        internal void RaiseUnblocked() =>
            Publish.ConnectionUnblockedAsync += Raise.Event<AsyncEventHandler<AsyncEventArgs>>(
                Publish, new AsyncEventArgs());

        internal int ChannelsOpened => Publish.ReceivedCalls().Count(c => c.GetMethodInfo().Name == "CreateChannelAsync");

        internal int PublishesStarted => Channel.ReceivedCalls().Count(c => c.GetMethodInfo().Name == "BasicPublishAsync");
    }

    // Opens the publish connection with a first, unblocked batch, so the adapter has subscribed to its events.
    private static async Task<Harness> CreateConnectedHarnessAsync(TimeProvider? timeProvider = null)
    {
        var logger = new CapturingLogger();
        var options = new RabbitMqTransportOptions { ConnectionString = "amqp://guest:guest@rabbit.example:5672/" };
        var adapter = new RabbitMqTransportAdapter(options, logger, timeProvider: timeProvider);

        IChannel channel = Substitute.For<IChannel>();
        channel.IsOpen.Returns(true);
        channel.CloseAsync(Arg.Any<CancellationToken>()).Returns(Task.CompletedTask);
        channel.DisposeAsync().Returns(_ => ValueTask.CompletedTask);
        channel.BasicPublishAsync(
                Arg.Any<string>(), Arg.Any<string>(), Arg.Any<bool>(), Arg.Any<BasicProperties>(),
                Arg.Any<ReadOnlyMemory<byte>>(), Arg.Any<CancellationToken>())
            .Returns(_ => ValueTask.CompletedTask);

        IConnection publish = Substitute.For<IConnection>();
        publish.IsOpen.Returns(true);
        publish.Endpoint.Returns(new AmqpTcpEndpoint("localhost", 5672));
        publish.CloseAsync(
                Arg.Any<ushort>(), Arg.Any<string>(), Arg.Any<TimeSpan>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(Task.CompletedTask);
        publish.DisposeAsync().Returns(_ => ValueTask.CompletedTask);
        publish.CreateChannelAsync(Arg.Any<CreateChannelOptions?>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(channel));

        adapter.CreateConnection = (factory, _) =>
        {
            factory.ClientProvidedName.Should().Be(PublishName);
            return Task.FromResult(publish);
        };

        var harness = new Harness { Adapter = adapter, Publish = publish, Channel = channel, Logger = logger };
        await adapter.SendBatchAsync([CreateMessage("warm-up")]).WaitAsync(Guard);
        return harness;
    }

    private static OutboundMessage CreateMessage(string routingKey) =>
        new(
            routingKey,
            new Dictionary<string, string> { ["BW-Exchange"] = "ex" },
            new byte[] { 1, 2, 3 },
            "application/json");

    [Fact]
    public async Task SendBatchAsync_WhenPublishConnectionBlocked_WaitsWithoutOpeningChannelUntilUnblocked()
    {
        // Arrange
        await using Harness h = await CreateConnectedHarnessAsync();
        int channelsBefore = h.ChannelsOpened;
        h.RaiseBlocked("low on memory");

        // Act
        Task<IReadOnlyList<SendResult>> send = h.Adapter.SendBatchAsync([CreateMessage("rk")]);
        await Task.Delay(SettleTime);

        // Assert
        send.IsCompleted.Should().BeFalse("a blocked publish connection is waited out, not failed");
        h.ChannelsOpened.Should().Be(channelsBefore, "no channel is opened while the connection is blocked");

        h.RaiseUnblocked();
        IReadOnlyList<SendResult> results = await send.WaitAsync(Guard);
        results.Should().ContainSingle().Which.IsConfirmed.Should().BeTrue();
        h.ChannelsOpened.Should().Be(channelsBefore + 1);
    }

    [Fact]
    public async Task SendBatchAsync_WhenBlockedAndCallerCancels_ThrowsOperationCanceledException()
    {
        // Arrange
        await using Harness h = await CreateConnectedHarnessAsync();
        h.RaiseBlocked("low on memory");
        using var cts = new CancellationTokenSource();
        Task<IReadOnlyList<SendResult>> send = h.Adapter.SendBatchAsync([CreateMessage("rk")], cts.Token);

        // Act
        await cts.CancelAsync();
        Func<Task> act = () => send.WaitAsync(Guard);

        // Assert
        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task SendBatchAsync_WhenChannelOpenTimesOutWhileBlocked_ResumesAfterUnblockWithoutFailing()
    {
        // Arrange: the channel request never gets an answer from the blocked broker and ends with a timeout.
        await using Harness h = await CreateConnectedHarnessAsync();
        var pendingOpen = new TaskCompletionSource<IChannel>(TaskCreationOptions.RunContinuationsAsynchronously);
        h.Publish.CreateChannelAsync(Arg.Any<CreateChannelOptions?>(), Arg.Any<CancellationToken>())
            .Returns(pendingOpen.Task, Task.FromResult(h.Channel));

        // Act
        Task<IReadOnlyList<SendResult>> send = h.Adapter.SendBatchAsync([CreateMessage("rk")]);
        h.RaiseBlocked("low on memory");
        pendingOpen.SetException(new TaskCanceledException());
        await Task.Delay(SettleTime);

        // Assert
        send.IsCompleted.Should().BeFalse("a failure caused by the block does not fail the batch");
        h.RaiseUnblocked();
        IReadOnlyList<SendResult> results = await send.WaitAsync(Guard);
        results.Should().ContainSingle().Which.IsConfirmed.Should().BeTrue();
    }

    [Fact]
    public async Task SendBatchAsync_WhenPublishFailsMidBatchWhileBlocked_ResumesFromFailedMessageOnly()
    {
        // Arrange: the second message of the batch is the one the blocked broker never confirms.
        await using Harness h = await CreateConnectedHarnessAsync();
        var pendingConfirm = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var publishedKeys = new List<string>();
        int call = 0;
        h.Channel.BasicPublishAsync(
                Arg.Any<string>(), Arg.Any<string>(), Arg.Any<bool>(), Arg.Any<BasicProperties>(),
                Arg.Any<ReadOnlyMemory<byte>>(), Arg.Any<CancellationToken>())
            .Returns(info =>
            {
                lock (publishedKeys)
                {
                    publishedKeys.Add(info.ArgAt<string>(1));
                }

                return Interlocked.Increment(ref call) == 2
                    ? new ValueTask(pendingConfirm.Task)
                    : ValueTask.CompletedTask;
            });

        // Act
        Task<IReadOnlyList<SendResult>> send = h.Adapter.SendBatchAsync([CreateMessage("m1"), CreateMessage("m2")]);
        h.RaiseBlocked("low on memory");
        pendingConfirm.SetException(new TaskCanceledException());
        await Task.Delay(SettleTime);
        send.IsCompleted.Should().BeFalse();
        h.RaiseUnblocked();
        IReadOnlyList<SendResult> results = await send.WaitAsync(Guard);

        // Assert
        results.Should().HaveCount(2).And.OnlyContain(r => r.IsConfirmed);
        publishedKeys.Should().Equal("m1", "m2", "m2");
    }

    [Fact]
    public async Task SendBatchAsync_WhenChannelOpenFailsWithoutBlock_PropagatesFailure()
    {
        // Arrange
        await using Harness h = await CreateConnectedHarnessAsync();
        h.Publish.CreateChannelAsync(Arg.Any<CreateChannelOptions?>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromException<IChannel>(new AlreadyClosedException(
                new ShutdownEventArgs(ShutdownInitiator.Library, 504, "closed"))));

        // Act
        Func<Task> send = () => h.Adapter.SendBatchAsync([CreateMessage("rk")]).WaitAsync(Guard);

        // Assert
        await send.Should().ThrowAsync<AlreadyClosedException>();
    }

    [Fact]
    public async Task SendBatchAsync_WhenChannelOpenFailsPersistentlyAfterUnblock_PropagatesFailureWithoutRetrying()
    {
        // Arrange: the connection went through a block earlier, but it is unblocked when the step runs.
        await using Harness h = await CreateConnectedHarnessAsync();
        h.RaiseBlocked("low on memory");
        h.RaiseUnblocked();
        int channelsBefore = h.ChannelsOpened;
        h.Publish.CreateChannelAsync(Arg.Any<CreateChannelOptions?>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromException<IChannel>(new TaskCanceledException()));

        // Act
        Func<Task> send = () => h.Adapter.SendBatchAsync([CreateMessage("rk")]).WaitAsync(Guard);

        // Assert: without a block transition during the step the failure is the bus's to count, not ours to retry.
        await send.Should().ThrowAsync<TaskCanceledException>();
        h.ChannelsOpened.Should().Be(channelsBefore + 1);
    }

    [Fact]
    public async Task SendBatchAsync_WhenAbandonedChannelCloseHangs_BoundsTheBackgroundClose()
    {
        // Arrange: the blocked broker never answers the close handshake of the channel the batch abandons.
        var time = new FakeTimeProvider();
        await using Harness h = await CreateConnectedHarnessAsync(time);
        var pendingConfirm = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int call = 0;
        h.Channel.BasicPublishAsync(
                Arg.Any<string>(), Arg.Any<string>(), Arg.Any<bool>(), Arg.Any<BasicProperties>(),
                Arg.Any<ReadOnlyMemory<byte>>(), Arg.Any<CancellationToken>())
            .Returns(_ => Interlocked.Increment(ref call) == 1
                ? new ValueTask(pendingConfirm.Task)
                : ValueTask.CompletedTask);
        // Only the abandoned (first) channel's close hangs; the resumed batch gets a second channel whose close
        // completes normally. Separate channels keep the test independent of which close runs first.
        h.Channel.CloseAsync(Arg.Any<CancellationToken>()).Returns(new TaskCompletionSource().Task);
        IChannel resumed = Substitute.For<IChannel>();
        resumed.IsOpen.Returns(true);
        resumed.CloseAsync(Arg.Any<CancellationToken>()).Returns(Task.CompletedTask);
        resumed.DisposeAsync().Returns(_ => ValueTask.CompletedTask);
        resumed.BasicPublishAsync(
                Arg.Any<string>(), Arg.Any<string>(), Arg.Any<bool>(), Arg.Any<BasicProperties>(),
                Arg.Any<ReadOnlyMemory<byte>>(), Arg.Any<CancellationToken>())
            .Returns(_ => ValueTask.CompletedTask);
        h.Publish.CreateChannelAsync(Arg.Any<CreateChannelOptions?>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(h.Channel), Task.FromResult(resumed));
        Task<IReadOnlyList<SendResult>> send = h.Adapter.SendBatchAsync([CreateMessage("rk")]);
        h.RaiseBlocked("low on memory");
        pendingConfirm.SetException(new TaskCanceledException());
        await WaitUntilAsync(() => PendingCloseCount(h.Adapter) == 1);

        // Act
        h.RaiseUnblocked();
        await send.WaitAsync(Guard);

        // Assert: the background close arms its fake-time budget only once the thread pool runs it, which can
        // be after any single Advance here, so keep moving time past the budget until the close finishes.
        await WaitUntilAsync(() =>
        {
            time.Advance(TimeSpan.FromSeconds(30));
            return PendingCloseCount(h.Adapter) == 0;
        });
    }

    private static int PendingCloseCount(RabbitMqTransportAdapter adapter) =>
        ((ConcurrentDictionary<Task, byte>)typeof(RabbitMqTransportAdapter)
            .GetField("_pendingConnectionCloses", BindingFlags.NonPublic | BindingFlags.Instance)!
            .GetValue(adapter)!).Count;

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        using var cts = new CancellationTokenSource(Guard);
        while (!condition())
        {
            await Task.Delay(10, cts.Token);
        }
    }

    [Fact]
    public async Task SendBatchAsync_WhenBlockedConnectionShutsDown_ReleasesTheWaitingBatch()
    {
        // Arrange
        await using Harness h = await CreateConnectedHarnessAsync();
        h.RaiseBlocked("low on memory");
        Task<IReadOnlyList<SendResult>> send = h.Adapter.SendBatchAsync([CreateMessage("rk")]);
        await Task.Delay(SettleTime);
        send.IsCompleted.Should().BeFalse();

        // Act
        h.Publish.ConnectionShutdownAsync += Raise.Event<AsyncEventHandler<ShutdownEventArgs>>(
            h.Publish, new ShutdownEventArgs(ShutdownInitiator.Peer, 320, "CONNECTION_FORCED"));

        // Assert
        IReadOnlyList<SendResult> results = await send.WaitAsync(Guard);
        results.Should().ContainSingle().Which.IsConfirmed.Should().BeTrue();
    }

    [Fact]
    public async Task SendBatchAsync_WhenBlockedConnectionRecovers_ReleasesTheWaitingBatch()
    {
        // Arrange
        await using Harness h = await CreateConnectedHarnessAsync();
        h.RaiseBlocked("low on memory");
        Task<IReadOnlyList<SendResult>> send = h.Adapter.SendBatchAsync([CreateMessage("rk")]);
        await Task.Delay(SettleTime);
        send.IsCompleted.Should().BeFalse();

        // Act
        h.Publish.RecoverySucceededAsync += Raise.Event<AsyncEventHandler<AsyncEventArgs>>(
            h.Publish, new AsyncEventArgs());

        // Assert
        await send.WaitAsync(Guard);
    }

    [Fact]
    public async Task ConnectionBlockedAndUnblocked_WhenRepeated_LogEachTransitionOnceWithBrokerReason()
    {
        // Arrange
        await using Harness h = await CreateConnectedHarnessAsync();

        // Act
        h.RaiseBlocked("low on memory");
        h.RaiseBlocked("low on memory");
        Task<IReadOnlyList<SendResult>> send = h.Adapter.SendBatchAsync([CreateMessage("rk")]);
        await Task.Delay(SettleTime);
        h.RaiseUnblocked();
        h.RaiseUnblocked();
        await send.WaitAsync(Guard);

        // Assert
        h.Logger.Events.Where(e => e.Level == LogLevel.Warning).Should().ContainSingle()
            .Which.Message.Should().Contain("low on memory");
        h.Logger.Events.Where(e => e.Level == LogLevel.Information && e.Message.Contains("unblocked"))
            .Should().ContainSingle();
    }

    [Fact]
    public void TryBlock_WhenAlreadyBlocked_ReportsNoTransition()
    {
        // Arrange
        var gate = new PublishBlockGate();

        // Act
        bool first = gate.TryBlock();
        bool second = gate.TryBlock();

        // Assert
        first.Should().BeTrue();
        second.Should().BeFalse();
        gate.BlockCount.Should().Be(1);
        gate.IsBlocked.Should().BeTrue();
    }

    [Fact]
    public async Task WaitUntilUnblockedAsync_WhenUnblocked_ReleasesWaiterAndCountsNextBlock()
    {
        // Arrange
        var gate = new PublishBlockGate();
        gate.TryBlock();
        Task wait = gate.WaitUntilUnblockedAsync(CancellationToken.None);
        wait.IsCompleted.Should().BeFalse();

        // Act
        bool unblocked = gate.TryUnblock();
        gate.TryBlock();

        // Assert
        unblocked.Should().BeTrue();
        await wait.WaitAsync(Guard);
        gate.IsBlocked.Should().BeTrue();
        gate.BlockCount.Should().Be(2);
    }

    private sealed class CapturingLogger : ILogger<RabbitMqTransportAdapter>
    {
        private readonly object _gate = new();
        private readonly List<(LogLevel Level, string Message)> _events = [];

        public IReadOnlyList<(LogLevel Level, string Message)> Events
        {
            get
            {
                lock (_gate)
                {
                    return _events.ToArray();
                }
            }
        }

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            lock (_gate)
            {
                _events.Add((logLevel, formatter(state, exception)));
            }
        }
    }
}
