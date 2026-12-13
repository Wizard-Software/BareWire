#pragma warning disable CA2012 // NSubstitute .Returns()/Received on ValueTask is a known false positive
using System.Buffers;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.ExceptionServices;
using AwesomeAssertions;
using BareWire.Abstractions.Exceptions;
using BareWire.Abstractions.Transport;
using BareWire.Transport.RabbitMQ;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using RabbitMQ.Client;

namespace BareWire.UnitTests.Transport.RabbitMq;

/// <summary>
/// Guards the limit on opening the publish connection (the first open from the durable park and every reopen are
/// bounded by <c>DelayedRedeliveryConfirmTimeout</c>) and the closing of replaced and late connections.
/// </summary>
public sealed class RabbitMqTransportAdapterPublishConnectionLimitTests
{
    private const string PublishName = "BareWire-publish";

    // Upper bound for an assertion that must not hang; never a fixed delay.
    // Only ends a test that hangs, so it leaves room for a busy build machine.
    private static readonly TimeSpan Guard = TimeSpan.FromSeconds(30);

    private static readonly TimeSpan Limit = TimeSpan.FromMilliseconds(200);

    private static RabbitMqTransportAdapter CreateAdapter(
        TimeProvider? timeProvider = null, ILogger<RabbitMqTransportAdapter>? logger = null)
    {
        var options = new RabbitMqTransportOptions
        {
            ConnectionString = "amqp://guest:s3cret-pw@secret-host.example:5672/",
            DelayedRedeliveryConfirmTimeout = Limit,
        };

        var adapter = new RabbitMqTransportAdapter(
            options,
            logger ?? new CapturingLogger<RabbitMqTransportAdapter>(),
            timeProvider: timeProvider);
        adapter.CreateConnection = (_, _) => Task.FromException<IConnection>(
            new InvalidOperationException("CreateConnection seam not configured by this test."));
        return adapter;
    }

    private static IConnection CreateOpenConnection(IChannel? channel = null)
    {
        IConnection connection = Substitute.For<IConnection>();
        connection.IsOpen.Returns(true);
        connection.Endpoint.Returns(new AmqpTcpEndpoint("localhost", 5672));
        connection.CloseAsync(
                Arg.Any<ushort>(), Arg.Any<string>(), Arg.Any<TimeSpan>(), Arg.Any<bool>(),
                Arg.Any<CancellationToken>())
            .Returns(Task.CompletedTask);
        connection.DisposeAsync().Returns(_ => ValueTask.CompletedTask);
        connection.CreateChannelAsync(Arg.Any<CreateChannelOptions?>(), Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromResult(channel ?? CreateOpenChannel()));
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
    private static Task InvokeEnsureConnectedAsync(RabbitMqTransportAdapter adapter) =>
        (Task)typeof(RabbitMqTransportAdapter)
            .GetMethod("EnsureConnectedAsync", BindingFlags.NonPublic | BindingFlags.Instance)!
            .Invoke(adapter, [CancellationToken.None])!;

    // EnsurePublishConnectedAsync is private and returns a ValueTask; an exception thrown synchronously by the
    // reflected call is unwrapped so the test sees the original exception instance.
    private static async Task<IConnection> InvokeEnsurePublishAsync(
        RabbitMqTransportAdapter adapter, bool boundOpen, CancellationToken cancellationToken = default)
    {
        MethodInfo? method = typeof(RabbitMqTransportAdapter)
            .GetMethod("EnsurePublishConnectedAsync", BindingFlags.NonPublic | BindingFlags.Instance);
        method.Should().NotBeNull("EnsurePublishConnectedAsync must exist on RabbitMqTransportAdapter");

        try
        {
            return await (ValueTask<IConnection>)method!.Invoke(adapter, [boundOpen, cancellationToken])!;
        }
        catch (TargetInvocationException ex) when (ex.InnerException is not null)
        {
            ExceptionDispatchInfo.Capture(ex.InnerException).Throw();
            throw;
        }
    }

    private static IConnection? GetPublishConnection(RabbitMqTransportAdapter adapter)
    {
        FieldInfo? field = typeof(RabbitMqTransportAdapter)
            .GetField("_publishConnection", BindingFlags.NonPublic | BindingFlags.Instance);
        field.Should().NotBeNull("_publishConnection field must exist on RabbitMqTransportAdapter");
        return (IConnection?)field!.GetValue(adapter);
    }

    private static ConcurrentDictionary<string, IChannel> GetConsumerChannels(RabbitMqTransportAdapter adapter) =>
        (ConcurrentDictionary<string, IChannel>)typeof(RabbitMqTransportAdapter)
            .GetField("_activeConsumerChannels", BindingFlags.NonPublic | BindingFlags.Instance)!
            .GetValue(adapter)!;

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

    // A seam that never connects: it waits for its token and then ends cancelled.
    private static async Task<IConnection> HangUntilCancelledAsync(CancellationToken cancellationToken)
    {
        await Task.Delay(Timeout.Infinite, cancellationToken);
        throw new InvalidOperationException("unreachable");
    }

    private static bool Received(IConnection connection, string method) =>
        connection.ReceivedCalls().Any(c => c.GetMethodInfo().Name == method);

    // Bounded poll for work that finishes in the background; never a fixed delay.
    private static async Task EventuallyAsync(Func<bool> condition)
    {
        using var cts = new CancellationTokenSource(Guard);
        while (!condition())
        {
            cts.Token.ThrowIfCancellationRequested();
            await Task.Delay(5, cts.Token);
        }
    }

    // Opens the publish connection through a first successful send, then reports it as closed, so the next use
    // reopens it.
    private static async Task<IConnection> OpenThenMarkClosedAsync(RabbitMqTransportAdapter adapter, IConnection first)
    {
        await adapter.SendBatchAsync([CreateOutboundMessage()]).WaitAsync(Guard);
        first.IsOpen.Returns(false);
        return first;
    }

    [Fact]
    public async Task SendBatchAsync_WhenPublishConnectionReopenHangs_FailsWithTimeoutWithinLimit()
    {
        // Arrange
        await using RabbitMqTransportAdapter adapter = CreateAdapter();
        IConnection first = CreateOpenConnection();
        int calls = 0;
        adapter.CreateConnection = (_, ct) =>
            Interlocked.Increment(ref calls) == 1 ? Task.FromResult(first) : HangUntilCancelledAsync(ct);
        await OpenThenMarkClosedAsync(adapter, first);

        // Act
        Func<Task> act = () => adapter.SendBatchAsync([CreateOutboundMessage()]).WaitAsync(Guard);

        // Assert
        (await act.Should().ThrowAsync<BareWireTransportException>()).WithInnerException<TimeoutException>();
    }

    [Fact]
    public async Task SendBatchAsync_WhenFirstPublishOpenHangs_IsNotBoundedAndHonoursCallerCancellation()
    {
        // Arrange
        await using RabbitMqTransportAdapter adapter = CreateAdapter();
        adapter.CreateConnection = (_, ct) => HangUntilCancelledAsync(ct);
        using var cts = new CancellationTokenSource();
        var stopwatch = Stopwatch.StartNew();
        cts.CancelAfter(TimeSpan.FromMilliseconds(600));

        // Act
        Func<Task> act = () => adapter.SendBatchAsync([CreateOutboundMessage()], cts.Token).WaitAsync(Guard);

        // Assert — the 600 ms caller cancellation, not the 200 ms limit, ends the first open. The bound sits well
        // above the limit but below 600 ms: a cancellation timer can fire a few milliseconds before the stopwatch
        // reaches its due time, so asserting the exact 600 ms made the test flaky.
        await act.Should().ThrowAsync<OperationCanceledException>();
        stopwatch.Elapsed.Should().BeGreaterThanOrEqualTo(TimeSpan.FromMilliseconds(500));
    }

    [Fact]
    public async Task ParkHeadDurablyAsync_WhenPublishConnectionOpenHangs_ReturnsChannelUnavailableWithinLimit()
    {
        // Arrange
        await using RabbitMqTransportAdapter adapter = CreateAdapter();
        IConnection consume = CreateOpenConnection();
        adapter.CreateConnection = (factory, ct) =>
            factory.ClientProvidedName == PublishName ? HangUntilCancelledAsync(ct) : Task.FromResult(consume);
        await InvokeEnsureConnectedAsync(adapter).WaitAsync(Guard);
        IChannel consumer = CreateOpenChannel();
        GetConsumerChannels(adapter)["ch-1"] = consumer;
        using InboundMessage message = CreateInboundMessage("ch-1", deliveryTag: 42);

        // Act
        DurableSettlementResult result =
            await adapter.ParkHeadDurablyAsync(message, "dlx", "dlq").WaitAsync(Guard);

        // Assert
        result.IsDurablyConfirmed.Should().BeFalse();
        result.FailureReason.Should().Be("channel unavailable");
        await consumer.DidNotReceive().BasicAckAsync(Arg.Any<ulong>(), Arg.Any<bool>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task EnsurePublishConnectedAsync_WhenLockHeldBeyondLimit_ThrowsTimeoutException()
    {
        // Arrange — an unbounded first open from SendBatchAsync holds the publish lock while it hangs.
        await using RabbitMqTransportAdapter adapter = CreateAdapter();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        adapter.CreateConnection = (_, ct) =>
        {
            entered.TrySetResult();
            return HangUntilCancelledAsync(ct);
        };
        using var cts = new CancellationTokenSource();
        Task send = adapter.SendBatchAsync([CreateOutboundMessage()], cts.Token);
        await entered.Task.WaitAsync(Guard);

        try
        {
            // Act
            Func<Task> act = () => InvokeEnsurePublishAsync(adapter, boundOpen: true).WaitAsync(Guard);

            // Assert
            await act.Should().ThrowAsync<TimeoutException>();
        }
        finally
        {
            await cts.CancelAsync();
            try
            {
                await send;
            }
            catch (OperationCanceledException)
            {
                // Expected: the unbounded open ends with the caller's cancellation.
            }
        }
    }

    [Fact]
    public async Task EnsurePublishConnectedAsync_WhenSeamIgnoresTokenAndCompletesLate_ClosesLateConnection()
    {
        // Arrange
        await using RabbitMqTransportAdapter adapter = CreateAdapter();
        var seam = new TaskCompletionSource<IConnection>(TaskCreationOptions.RunContinuationsAsynchronously);
        adapter.CreateConnection = (_, _) => seam.Task;
        IConnection late = CreateOpenConnection();

        // Act
        Func<Task> act = () => InvokeEnsurePublishAsync(adapter, boundOpen: true).WaitAsync(Guard);
        await act.Should().ThrowAsync<TimeoutException>();
        seam.SetResult(late);

        // Assert
        await EventuallyAsync(() => Received(late, "DisposeAsync"));
        await late.Received(1).CloseAsync(
            Arg.Any<ushort>(), Arg.Any<string>(), Arg.Any<TimeSpan>(), Arg.Any<bool>(), Arg.Any<CancellationToken>());
        await late.Received(1).DisposeAsync();
        GetPublishConnection(adapter).Should().BeNull();
    }

    [Fact]
    public async Task EnsurePublishConnectedAsync_WhenLimitCancelledAndSeamAlreadyCompleted_ClosesConnectionOnce()
    {
        // Arrange — the seam lets the limit elapse (the fake clock fires the limit source synchronously) and then
        // returns an already completed connection.
        var time = new FakeTimeProvider();
        await using RabbitMqTransportAdapter adapter = CreateAdapter(time);
        IConnection late = CreateOpenConnection();
        adapter.CreateConnection = (_, _) =>
        {
            time.Advance(Limit + TimeSpan.FromMilliseconds(50));
            return Task.FromResult(late);
        };

        // Act
        Func<Task> act = () => InvokeEnsurePublishAsync(adapter, boundOpen: true).WaitAsync(Guard);
        await act.Should().ThrowAsync<TimeoutException>();

        // Assert
        await EventuallyAsync(() => Received(late, "DisposeAsync"));
        await late.Received(1).CloseAsync(
            Arg.Any<ushort>(), Arg.Any<string>(), Arg.Any<TimeSpan>(), Arg.Any<bool>(), Arg.Any<CancellationToken>());
        await late.Received(1).DisposeAsync();
        GetPublishConnection(adapter).Should().BeNull();
    }

    [Fact]
    public async Task EnsurePublishConnectedAsync_WhenSeamThrowsWithoutCancellation_RethrowsSameException()
    {
        // Arrange
        await using RabbitMqTransportAdapter adapter = CreateAdapter();
        var boom = new IOException("boom");
        adapter.CreateConnection = (_, _) => Task.FromException<IConnection>(boom);

        // Act
        Func<Task> act = () => InvokeEnsurePublishAsync(adapter, boundOpen: true).WaitAsync(Guard);

        // Assert
        (await act.Should().ThrowExactlyAsync<IOException>()).Which.Should().BeSameAs(boom);
    }

    [Fact]
    public async Task EnsurePublishConnectedAsync_WhenCallerCancelsDuringBoundedOpen_ThrowsOperationCanceled()
    {
        // Arrange
        await using RabbitMqTransportAdapter adapter = CreateAdapter();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        adapter.CreateConnection = (_, ct) =>
        {
            entered.TrySetResult();
            return HangUntilCancelledAsync(ct);
        };
        using var cts = new CancellationTokenSource();
        Task<IConnection> pending = InvokeEnsurePublishAsync(adapter, boundOpen: true, cts.Token);
        await entered.Task.WaitAsync(Guard);

        // Act
        await cts.CancelAsync();
        Func<Task> act = () => pending.WaitAsync(Guard);

        // Assert
        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task EnsurePublishConnectedAsync_WhenDisposedDuringBoundedOpen_ThrowsObjectDisposed()
    {
        // Arrange
        await using RabbitMqTransportAdapter adapter = CreateAdapter();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        adapter.CreateConnection = (_, ct) =>
        {
            entered.TrySetResult();
            return HangUntilCancelledAsync(ct);
        };
        Task<IConnection> pending = InvokeEnsurePublishAsync(adapter, boundOpen: true);
        await entered.Task.WaitAsync(Guard);

        // Act
        await adapter.DisposeAsync();
        Func<Task> act = () => pending.WaitAsync(Guard);

        // Assert
        await act.Should().ThrowAsync<ObjectDisposedException>();
    }

    [Fact]
    public async Task SendBatchAsync_WhenPublishConnectionReopened_ClosesReplacedConnectionExactlyOnce()
    {
        // Arrange
        await using RabbitMqTransportAdapter adapter = CreateAdapter();
        IConnection first = CreateOpenConnection();
        IConnection second = CreateOpenConnection();
        int calls = 0;
        adapter.CreateConnection = (_, _) => Task.FromResult(Interlocked.Increment(ref calls) == 1 ? first : second);
        await OpenThenMarkClosedAsync(adapter, first);

        // Act
        await adapter.SendBatchAsync([CreateOutboundMessage()]).WaitAsync(Guard);

        // Assert
        await EventuallyAsync(() => Received(first, "DisposeAsync"));
        await first.Received(1).CloseAsync(
            Arg.Any<ushort>(), Arg.Any<string>(), Arg.Any<TimeSpan>(), Arg.Any<bool>(), Arg.Any<CancellationToken>());
        await first.Received(1).DisposeAsync();
        await second.DidNotReceive().CloseAsync(
            Arg.Any<ushort>(), Arg.Any<string>(), Arg.Any<TimeSpan>(), Arg.Any<bool>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task SendBatchAsync_WhenReplacedConnectionCloseHangs_ReturnsBeforeCloseCompletes()
    {
        // Arrange
        await using RabbitMqTransportAdapter adapter = CreateAdapter();
        IConnection first = CreateOpenConnection();
        IConnection second = CreateOpenConnection();
        var closeGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        first.CloseAsync(
                Arg.Any<ushort>(), Arg.Any<string>(), Arg.Any<TimeSpan>(), Arg.Any<bool>(),
                Arg.Any<CancellationToken>())
            .Returns(_ => closeGate.Task);
        int calls = 0;
        adapter.CreateConnection = (_, _) => Task.FromResult(Interlocked.Increment(ref calls) == 1 ? first : second);
        await OpenThenMarkClosedAsync(adapter, first);

        try
        {
            // Act
            Func<Task> act = () => adapter.SendBatchAsync([CreateOutboundMessage()]).WaitAsync(Guard);

            // Assert — the send returns although the replaced connection's close has not completed.
            await act.Should().NotThrowAsync();
            await EventuallyAsync(() => Received(first, "CloseAsync"));
            closeGate.Task.IsCompleted.Should().BeFalse();
        }
        finally
        {
            closeGate.TrySetResult();
        }
    }

    [Fact]
    public async Task DisposeAsync_WhenReplacedConnectionCloseInProgress_AwaitsItBeforeReturning()
    {
        // Arrange — the clock stands still, so no time limit of the adapter ends the wait.
        await using RabbitMqTransportAdapter adapter = CreateAdapter(new FakeTimeProvider());
        IConnection first = CreateOpenConnection();
        IConnection second = CreateOpenConnection();
        var closeGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        first.CloseAsync(
                Arg.Any<ushort>(), Arg.Any<string>(), Arg.Any<TimeSpan>(), Arg.Any<bool>(),
                Arg.Any<CancellationToken>())
            .Returns(_ => closeGate.Task);
        int calls = 0;
        adapter.CreateConnection = (_, _) => Task.FromResult(Interlocked.Increment(ref calls) == 1 ? first : second);
        await OpenThenMarkClosedAsync(adapter, first);
        await adapter.SendBatchAsync([CreateOutboundMessage()]).WaitAsync(Guard);
        await EventuallyAsync(() => Received(first, "CloseAsync"));

        try
        {
            // Act
            Task dispose = adapter.DisposeAsync().AsTask();
            bool returnedEarly = dispose.IsCompleted;
            closeGate.SetResult();
            await dispose.WaitAsync(Guard);

            // Assert — the background close finished (and disposed the connection) before DisposeAsync returned.
            returnedEarly.Should().BeFalse();
            await first.Received(1).DisposeAsync();
        }
        finally
        {
            closeGate.TrySetResult();
        }
    }

    [Fact]
    public async Task EnsurePublishConnectedAsync_WhenSeamWrapsLimitCancellation_ThrowsTimeoutWithInner()
    {
        // Arrange — the limit elapses while the seam runs (the fake clock fires the limit source synchronously) and
        // the client reports the cancellation wrapped in another exception type.
        var time = new FakeTimeProvider();
        await using RabbitMqTransportAdapter adapter = CreateAdapter(time);
        adapter.CreateConnection = (_, _) =>
        {
            time.Advance(Limit + TimeSpan.FromMilliseconds(50));
            return Task.FromException<IConnection>(new InvalidOperationException("wrapped"));
        };

        // Act
        Func<Task> act = () => InvokeEnsurePublishAsync(adapter, boundOpen: true).WaitAsync(Guard);

        // Assert
        (await act.Should().ThrowAsync<TimeoutException>()).WithInnerException<InvalidOperationException>();
    }

    [Fact]
    public async Task EnsurePublishConnectedAsync_WhenLateOpenFails_LogsWarningWithoutUri()
    {
        // Arrange
        var logger = new CapturingLogger<RabbitMqTransportAdapter>();
        await using RabbitMqTransportAdapter adapter = CreateAdapter(logger: logger);
        var seam = new TaskCompletionSource<IConnection>(TaskCreationOptions.RunContinuationsAsynchronously);
        adapter.CreateConnection = (_, _) => seam.Task;

        // Act
        Func<Task> act = () => InvokeEnsurePublishAsync(adapter, boundOpen: true).WaitAsync(Guard);
        await act.Should().ThrowAsync<TimeoutException>();
        seam.SetException(new IOException("late failure"));

        // Assert
        await EventuallyAsync(() => logger.Events.Any(e => e.Level == LogLevel.Warning));
        (LogLevel Level, string Message) warning = logger.Events.Single(e => e.Level == LogLevel.Warning);
        warning.Message.Should().NotContain("secret-host.example").And.NotContain("s3cret-pw");
    }

    /// <summary>Minimal logger that captures emitted log events for assertion.</summary>
    private sealed class CapturingLogger<T> : ILogger<T>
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

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            lock (_gate)
            {
                _events.Add((logLevel, formatter(state, exception)));
            }
        }
    }
}
