#pragma warning disable CA2012 // NSubstitute .Returns() on ValueTask is a known false positive
using System.Reflection;
using AwesomeAssertions;
using BareWire.Abstractions.Exceptions;
using BareWire.Transport.RabbitMQ;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using RabbitMQ.Client;

namespace BareWire.UnitTests.Transport.RabbitMq;

/// <summary>
/// Characterizes the connection lifecycle of the adapter: single-flight creation, reuse, reconnect after the
/// connection closed, factory failure and dispose.
/// </summary>
public sealed class RabbitMqTransportAdapterConnectionLifecycleCharacterizationTests
{
    // Upper bound for an assertion that must not hang; never a fixed delay.
    private static readonly TimeSpan Guard = TimeSpan.FromSeconds(5);

    private static RabbitMqTransportAdapter CreateAdapter()
    {
        var adapter = new RabbitMqTransportAdapter(
            new RabbitMqTransportOptions { ConnectionString = "amqp://guest:guest@rabbit.example:5672/" },
            NullLogger<RabbitMqTransportAdapter>.Instance);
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

    // EnsureConnectedAsync is private; the call is made through reflection, like the neighbouring adapter tests.
    private static Task InvokeEnsureConnectedAsync(RabbitMqTransportAdapter adapter, CancellationToken cancellationToken) =>
        (Task)typeof(RabbitMqTransportAdapter)
            .GetMethod("EnsureConnectedAsync", BindingFlags.NonPublic | BindingFlags.Instance)!
            .Invoke(adapter, [cancellationToken])!;

    private static IConnection? GetConnectionField(RabbitMqTransportAdapter adapter)
    {
        FieldInfo? field = typeof(RabbitMqTransportAdapter)
            .GetField("_connection", BindingFlags.NonPublic | BindingFlags.Instance);

        field.Should().NotBeNull("_connection field must exist on RabbitMqTransportAdapter");

        return (IConnection?)field!.GetValue(adapter);
    }

    private static Task ReceivedClose(IConnection connection, int count) =>
        connection.Received(count).CloseAsync(
            Arg.Any<ushort>(), Arg.Any<string>(), Arg.Any<TimeSpan>(), Arg.Any<bool>(), Arg.Any<CancellationToken>());

    [Fact]
    public async Task EnsureConnectedAsync_WhenSixteenCallersQueueBehindGatedFactory_CreatesExactlyOneConnection()
    {
        // Arrange
        // Distinct from EnsureConnectedAsync_WhenCalledConcurrentlyWithoutDispose_CreatesConnectionOnce: fifteen
        // queued waiters, all blocked before release, and field identity.
        await using RabbitMqTransportAdapter adapter = CreateAdapter();
        IConnection connection = CreateOpenConnection();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<IConnection>(TaskCreationOptions.RunContinuationsAsynchronously);
        int factoryCalls = 0;
        adapter.CreateConnection = (_, _) =>
        {
            Interlocked.Increment(ref factoryCalls);
            started.TrySetResult();
            return release.Task;
        };

        Task first = InvokeEnsureConnectedAsync(adapter, CancellationToken.None);
        await started.Task.WaitAsync(Guard);
        Task[] waiters = Enumerable.Range(0, 15)
            .Select(_ => InvokeEnsureConnectedAsync(adapter, CancellationToken.None))
            .ToArray();

        // Assert — every waiter is queued on the connection lock.
        waiters.Should().OnlyContain(t => !t.IsCompleted);
        Volatile.Read(ref factoryCalls).Should().Be(1);

        // Act
        release.SetResult(connection);
        await Task.WhenAll(waiters.Prepend(first)).WaitAsync(Guard);

        // Assert
        Volatile.Read(ref factoryCalls).Should().Be(1);
        ReferenceEquals(GetConnectionField(adapter), connection).Should().BeTrue();
    }

    [Fact]
    public async Task EnsureConnectedAsync_WhenConnectionStillOpen_DoesNotCallFactoryAgain()
    {
        // Arrange
        await using RabbitMqTransportAdapter adapter = CreateAdapter();
        IConnection connection = CreateOpenConnection();
        int factoryCalls = 0;
        adapter.CreateConnection = (_, _) =>
        {
            Interlocked.Increment(ref factoryCalls);
            return Task.FromResult(connection);
        };

        // Act
        await InvokeEnsureConnectedAsync(adapter, CancellationToken.None).WaitAsync(Guard);
        await InvokeEnsureConnectedAsync(adapter, CancellationToken.None).WaitAsync(Guard);

        // Assert
        Volatile.Read(ref factoryCalls).Should().Be(1);
    }

    [Fact]
    public async Task EnsureConnectedAsync_WhenConnectionNoLongerOpen_CreatesNewConnectionAndLeavesOldOneOpen()
    {
        // Arrange
        await using RabbitMqTransportAdapter adapter = CreateAdapter();
        IConnection first = CreateOpenConnection();
        bool firstOpen = true;
        first.IsOpen.Returns(_ => firstOpen);
        IConnection second = CreateOpenConnection();
        var queue = new Queue<IConnection>([first, second]);
        int factoryCalls = 0;
        adapter.CreateConnection = (_, _) =>
        {
            Interlocked.Increment(ref factoryCalls);
            return Task.FromResult(queue.Dequeue());
        };

        // Act
        await InvokeEnsureConnectedAsync(adapter, CancellationToken.None).WaitAsync(Guard);
        firstOpen = false;
        await InvokeEnsureConnectedAsync(adapter, CancellationToken.None).WaitAsync(Guard);

        // Assert
        Volatile.Read(ref factoryCalls).Should().Be(2);
        ReferenceEquals(GetConnectionField(adapter), second).Should().BeTrue();

        // Characterization: current behavior, not the target contract. The replaced connection is neither closed
        // nor disposed on reconnect.
        await ReceivedClose(first, 0);
        await first.Received(0).DisposeAsync();
    }

    [Fact]
    public async Task SendBatchAsync_WhenFactoryThrows_ThrowsBareWireTransportExceptionWithInnerException()
    {
        // Arrange
        await using RabbitMqTransportAdapter adapter = CreateAdapter();
        var failure = new InvalidOperationException("boom");
        adapter.CreateConnection = (_, _) => Task.FromException<IConnection>(failure);

        // Act
        Func<Task> send = () => adapter.SendBatchAsync([]).WaitAsync(Guard);

        // Assert
        BareWireTransportException ex = (await send.Should().ThrowAsync<BareWireTransportException>()).Which;
        ex.InnerException.Should().BeSameAs(failure);
    }

    [Fact]
    public async Task EnsureConnectedAsync_AfterDispose_ThrowsObjectDisposedWithoutCallingFactory()
    {
        // Arrange
        await using RabbitMqTransportAdapter adapter = CreateAdapter();
        int factoryCalls = 0;
        adapter.CreateConnection = (_, _) =>
        {
            Interlocked.Increment(ref factoryCalls);
            return Task.FromResult(CreateOpenConnection());
        };
        await adapter.DisposeAsync();

        // Act
        Func<Task> ensure = () => InvokeEnsureConnectedAsync(adapter, CancellationToken.None).WaitAsync(Guard);

        // Assert
        await ensure.Should().ThrowAsync<ObjectDisposedException>();
        Volatile.Read(ref factoryCalls).Should().Be(0);
    }

    [Fact]
    public async Task DisposeAsync_WhenCalledTwice_ClosesConnectionOnlyOnce()
    {
        // Arrange
        // Distinct from existing dispose tests: a second DisposeAsync is a no-op.
        await using RabbitMqTransportAdapter adapter = CreateAdapter();
        IConnection connection = CreateOpenConnection();
        adapter.CreateConnection = (_, _) => Task.FromResult(connection);
        await InvokeEnsureConnectedAsync(adapter, CancellationToken.None).WaitAsync(Guard);

        // Act
        await adapter.DisposeAsync();
        await adapter.DisposeAsync();

        // Assert
        await ReceivedClose(connection, 1);
        await connection.Received(1).DisposeAsync();
    }
}
