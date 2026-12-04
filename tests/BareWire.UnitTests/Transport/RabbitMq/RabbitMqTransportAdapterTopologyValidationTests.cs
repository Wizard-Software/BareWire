#pragma warning disable CA2012 // NSubstitute .Returns()/Received on ValueTask is a known false positive
using System.Collections.Concurrent;
using System.Text;
using AwesomeAssertions;
using BareWire.Abstractions.Exceptions;
using BareWire.Abstractions.Topology;
using BareWire.Abstractions.Transport;
using BareWire.Transport.RabbitMQ;
using BareWire.Transport.RabbitMQ.Configuration;
using BareWire.Transport.RabbitMQ.Topology;
using BareWire.UnitTests.Transport.InMemory;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;
using RabbitMQ.Client.Exceptions;
using Xunit;

namespace BareWire.UnitTests.Transport.RabbitMq;

/// <summary>
/// Guards the topology validation the RabbitMQ adapter runs in its transport start hook: configuration errors surface
/// before any connection opens, the broker is asked passively (one throw-away channel per queue) only about the level
/// queues the bus does not deploy, the probe is bounded, and a failed validation closes only what this start opened.
/// </summary>
public sealed class RabbitMqTransportAdapterTopologyValidationTests
{
    private const string ConsumeName = "BareWire-consume";
    private const string PublishName = "BareWire-publish";
    private const string FirstLevelQueue = "orders.delayed-redelivery.1m";
    private const string SecondLevelQueue = "orders.delayed-redelivery.5m";

    private static readonly TimeSpan OneMinute = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan FiveMinutes = TimeSpan.FromMinutes(5);

    // Upper bound for an assertion that must not hang; never a fixed delay.
    private static readonly TimeSpan Guard = TimeSpan.FromSeconds(10);

    private delegate Task<IConnection> OpenBehaviour(string role, int ordinal, CancellationToken cancellationToken);

    private sealed class Harness : IAsyncDisposable
    {
        private readonly ConcurrentDictionary<string, int> _ordinals = new();
        private readonly string? _brokerVersion;
        private int _probeCalls;

        internal Harness(
            Action<ITopologyConfigurator>? configureTopology = null,
            OpenBehaviour? open = null,
            string? brokerVersion = "4.4.0",
            bool declareCascade = true)
        {
            _brokerVersion = brokerVersion;

            var configurator = new RabbitMqConfigurator();
            configurator.Host("amqp://guest:s3cret@localhost:5672/");
            configurator.ConfigureTopology(t =>
            {
                if (declareCascade)
                {
                    t.DeclareDelayedRedelivery("orders", OneMinute, FiveMinutes);
                }

                configureTopology?.Invoke(t);
            });
            Options = configurator.Build();

            Time = new FakeTimeProvider();
            Logger = new CapturingLogger<RabbitMqTransportAdapter>();
            Adapter = new RabbitMqTransportAdapter(Options, Logger, timeProvider: Time);
            Adapter.CreateConnection = (factory, cancellationToken) =>
            {
                string role = factory.ClientProvidedName ?? "<unset>";
                int ordinal = _ordinals.AddOrUpdate(role, 1, static (_, current) => current + 1);
                Names.Enqueue(role);
                return open is null
                    ? Task.FromResult(NewConnection(role))
                    : open(role, ordinal, cancellationToken);
            };
        }

        internal RabbitMqTransportOptions Options { get; }

        internal FakeTimeProvider Time { get; }

        internal CapturingLogger<RabbitMqTransportAdapter> Logger { get; }

        internal RabbitMqTransportAdapter Adapter { get; }

        internal ITransportStartHook Hook => Adapter;

        internal ConcurrentQueue<string> Names { get; } = new();

        internal ConcurrentQueue<(string Role, IConnection Connection)> Created { get; } = new();

        internal ConcurrentQueue<IChannel> Channels { get; } = new();

        // The queues whose passive declare the broker answers with 404, and extra failures per queue.
        internal ConcurrentDictionary<string, Exception> PassiveFailures { get; } = new(StringComparer.Ordinal);

        internal Func<IChannel, Task>? ConfigureChannelClose { get; set; }

        internal int ProbeCalls => Volatile.Read(ref _probeCalls);

        internal int CountOf(string role) => Names.Count(n => n == role);

        internal IConnection[] CreatedFor(string role) =>
            [.. Created.Where(c => c.Role == role).Select(c => c.Connection)];

        internal Task<bool> CountingProbe(IConnection connection, string queue, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _probeCalls);
            return Task.FromResult(!PassiveFailures.ContainsKey(queue));
        }

        internal IConnection NewConnection(string role)
        {
            IConnection connection = Substitute.For<IConnection>();
            connection.IsOpen.Returns(true);
            connection.Endpoint.Returns(new AmqpTcpEndpoint("localhost", 5672));
            connection.ServerProperties.Returns(_brokerVersion is null
                ? null
                : new Dictionary<string, object?> { ["version"] = Encoding.UTF8.GetBytes(_brokerVersion) });
            connection.CloseAsync(
                    Arg.Any<ushort>(), Arg.Any<string>(), Arg.Any<TimeSpan>(), Arg.Any<bool>(),
                    Arg.Any<CancellationToken>())
                .Returns(Task.CompletedTask);
            connection.DisposeAsync().Returns(_ => ValueTask.CompletedTask);
            connection.CreateChannelAsync(Arg.Any<CreateChannelOptions?>(), Arg.Any<CancellationToken>())
                .Returns(_ => Task.FromResult(NewChannel()));
            Created.Enqueue((role, connection));
            return connection;
        }

        private IChannel NewChannel()
        {
            IChannel channel = Substitute.For<IChannel>();
            channel.IsOpen.Returns(true);
            channel.QueueDeclarePassiveAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
                .Returns(call =>
                {
                    string queue = call.ArgAt<string>(0);
                    return PassiveFailures.TryGetValue(queue, out Exception? failure)
                        ? Task.FromException<QueueDeclareOk>(failure)
                        : Task.FromResult(new QueueDeclareOk(queue, 0, 0));
                });
            channel.CloseAsync(Arg.Any<ushort>(), Arg.Any<string>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
                .Returns(_ => ConfigureChannelClose?.Invoke(channel) ?? Task.CompletedTask);
            channel.DisposeAsync().Returns(_ => ValueTask.CompletedTask);
            Channels.Enqueue(channel);
            return channel;
        }

        public ValueTask DisposeAsync() => Adapter.DisposeAsync();
    }

    private static TransportStartContext Ctx(TopologyDeclaration? topology = null) =>
        new(
            ["orders"],
            topology,
            new Dictionary<string, IReadOnlyList<TimeSpan>>(StringComparer.Ordinal)
            {
                ["orders"] = [OneMinute, FiveMinutes],
            });

    private static OperationInterruptedException NotFound(string queue) =>
        new(new ShutdownEventArgs(ShutdownInitiator.Peer, 404, $"NOT_FOUND - no queue '{queue}'"));

    private static bool WasDisposed(object substitute) =>
        substitute.ReceivedCalls().Any(call => call.GetMethodInfo().Name == "DisposeAsync");

    private static bool WasClosedOrDisposed(IConnection connection) =>
        connection.ReceivedCalls().Any(call => call.GetMethodInfo().Name is "CloseAsync" or "DisposeAsync");

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        async Task PollAsync()
        {
            while (!condition())
            {
                await Task.Delay(1).ConfigureAwait(false);
            }
        }

        await PollAsync().WaitAsync(Guard);
    }

    // ── Errors found before any connection opens ──────────────────────────────

    [Fact]
    public async Task OnBusStartingAsync_WhenEndpointHasNoDeclaration_ThrowsConfigurationExceptionBeforeOpeningConnections()
    {
        await using Harness h = new(declareCascade: false);

        Func<Task> act = () => h.Hook.OnBusStartingAsync(Ctx(), CancellationToken.None).WaitAsync(Guard);

        BareWireConfigurationException ex = (await act.Should().ThrowAsync<BareWireConfigurationException>()).Which;
        ex.OptionName.Should().Be("orders.DelayedRedelivery");
        h.Names.Should().BeEmpty();
    }

    [Fact]
    public async Task OnBusStartingAsync_WhenContextHasNoSchedules_SkipsTopologyValidation()
    {
        await using Harness h = new(declareCascade: false);
        h.Adapter.QueueExistsAsync = h.CountingProbe;

        await h.Hook.OnBusStartingAsync(new TransportStartContext(["orders"]), CancellationToken.None).WaitAsync(Guard);

        h.Names.Should().Equal(ConsumeName, PublishName);
        h.ProbeCalls.Should().Be(0);
    }

    // ── Passive declare ───────────────────────────────────────────────────────

    [Fact]
    public async Task OnBusStartingAsync_WhenLevelQueueMissingOnBroker_ThrowsConfigurationExceptionNamingQueue()
    {
        await using Harness h = new();
        h.PassiveFailures[SecondLevelQueue] = NotFound(SecondLevelQueue);
        h.Adapter.QueueExistsAsync = h.CountingProbe;

        Func<Task> act = () => h.Hook.OnBusStartingAsync(Ctx(), CancellationToken.None).WaitAsync(Guard);

        // A configuration error: the catch around opening the connections must not turn it into a transport error.
        BareWireConfigurationException ex = (await act.Should().ThrowAsync<BareWireConfigurationException>()).Which;
        ex.OptionName.Should().Be("DeclareDelayedRedelivery.LevelQueues");
        ex.OptionValue.Should().Be(SecondLevelQueue);
        h.ProbeCalls.Should().Be(2);
    }

    [Fact]
    public async Task OnBusStartingAsync_WhenLevelQueuesDeclaredByBus_DoesNotCheckPassively()
    {
        await using Harness h = new();
        h.Adapter.QueueExistsAsync = h.CountingProbe;

        await h.Hook.OnBusStartingAsync(Ctx(h.Options.Topology), CancellationToken.None).WaitAsync(Guard);

        h.ProbeCalls.Should().Be(0);
    }

    [Fact]
    public async Task OnBusStartingAsync_WhenAllLevelQueuesExist_StartsAndProbesOnConsumeConnectionOnly()
    {
        await using Harness h = new();

        await h.Hook.OnBusStartingAsync(Ctx(), CancellationToken.None).WaitAsync(Guard);

        h.Channels.Should().HaveCount(2, "each check gets its own throw-away channel");
        IConnection publish = h.CreatedFor(PublishName).Single();
        await publish.DidNotReceive().CreateChannelAsync(Arg.Any<CreateChannelOptions?>(), Arg.Any<CancellationToken>());
        await h.CreatedFor(ConsumeName).Single()
            .Received(2).CreateChannelAsync(Arg.Any<CreateChannelOptions?>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task OnBusStartingAsync_WhenPassiveDeclareGets404_ThrowsConfigurationExceptionAndDisposesEveryChannel()
    {
        await using Harness h = new();
        h.PassiveFailures[FirstLevelQueue] = NotFound(FirstLevelQueue);

        Func<Task> act = () => h.Hook.OnBusStartingAsync(Ctx(), CancellationToken.None).WaitAsync(Guard);

        BareWireConfigurationException ex = (await act.Should().ThrowAsync<BareWireConfigurationException>()).Which;
        ex.OptionValue.Should().Be(FirstLevelQueue);
        h.Channels.Should().HaveCount(2);
        await WaitUntilAsync(() => h.Channels.All(WasDisposed));
    }

    [Fact]
    public async Task OnBusStartingAsync_WhenPassiveCheckFailsWithTransportError_ThrowsTransportExceptionWithoutUri()
    {
        await using Harness h = new();
        var failure = new AlreadyClosedException(
            new ShutdownEventArgs(ShutdownInitiator.Peer, 320, "CONNECTION_FORCED amqp://guest:s3cret@localhost:5672/"));
        h.Adapter.QueueExistsAsync = (_, _, _) => Task.FromException<bool>(failure);

        Func<Task> act = () => h.Hook.OnBusStartingAsync(Ctx(), CancellationToken.None).WaitAsync(Guard);

        BareWireTransportException ex = (await act.Should().ThrowAsync<BareWireTransportException>()).Which;
        ex.InnerException.Should().BeSameAs(failure);
        ex.Message.Should().NotContain("s3cret").And.NotContain("amqp://");
        ex.EndpointAddress.Should().BeNull();
        h.Logger.Entries.Should().OnlyContain(e => !e.Message.Contains("s3cret"));
    }

    [Fact]
    public async Task OnBusStartingAsync_WhenProbeThrowsNonTransportException_PropagatesUnwrapped()
    {
        await using Harness h = new();
        var failure = new InvalidOperationException("programmer error");
        h.Adapter.QueueExistsAsync = (_, _, _) => Task.FromException<bool>(failure);

        Func<Task> act = () => h.Hook.OnBusStartingAsync(Ctx(), CancellationToken.None).WaitAsync(Guard);

        (await act.Should().ThrowAsync<InvalidOperationException>()).Which.Should().BeSameAs(failure);
    }

    [Fact]
    public async Task OnBusStartingAsync_WhenProbeThrowsStrayOperationCanceled_ThrowsTransportException()
    {
        await using Harness h = new();
        var stray = new OperationCanceledException("not caused by any of our tokens");
        h.Adapter.QueueExistsAsync = (_, _, _) => Task.FromException<bool>(stray);

        Func<Task> act = () => h.Hook.OnBusStartingAsync(Ctx(), CancellationToken.None).WaitAsync(Guard);

        BareWireTransportException ex = (await act.Should().ThrowAsync<BareWireTransportException>()).Which;
        ex.InnerException.Should().BeSameAs(stray);
    }

    [Fact]
    public async Task OnBusStartingAsync_WhenCallerCancelsDuringProbe_ThrowsOperationCanceledUnwrapped()
    {
        await using Harness h = new();
        using var cts = new CancellationTokenSource();
        h.Adapter.QueueExistsAsync = async (_, _, token) =>
        {
            await cts.CancelAsync();
            await Task.Delay(Timeout.Infinite, token).ConfigureAwait(false);
            return true;
        };

        Func<Task> act = () => h.Hook.OnBusStartingAsync(Ctx(), cts.Token).WaitAsync(Guard);

        OperationCanceledException ex = (await act.Should().ThrowAsync<OperationCanceledException>()).Which;
        ex.Should().NotBeOfType<BareWireTransportException>();
    }

    [Fact]
    public async Task OnBusStartingAsync_WhenCallerCancelsAndClientWrapsCancellation_ThrowsOperationCanceled()
    {
        await using Harness h = new();
        using var cts = new CancellationTokenSource();
        var wrapped = new InvalidOperationException("wrapped", new OperationCanceledException());
        h.Adapter.QueueExistsAsync = (_, _, _) =>
        {
            // Cancels, then hands back an already failed task: the failure the client reports for the cancellation.
            cts.Cancel();
            return Task.FromException<bool>(wrapped);
        };

        Func<Task> act = () => h.Hook.OnBusStartingAsync(Ctx(), cts.Token).WaitAsync(Guard);

        OperationCanceledException ex = (await act.Should().ThrowAsync<OperationCanceledException>()).Which;
        ex.InnerException.Should().BeSameAs(wrapped);
        ex.CancellationToken.Should().Be(cts.Token);
    }

    [Fact]
    public async Task OnBusStartingAsync_WhenAdapterDisposedDuringProbe_ThrowsObjectDisposed()
    {
        await using Harness h = new();
        int entered = 0;
        h.Adapter.QueueExistsAsync = async (_, _, token) =>
        {
            Interlocked.Increment(ref entered);
            await Task.Delay(Timeout.Infinite, token).ConfigureAwait(false);
            return true;
        };

        Task call = h.Hook.OnBusStartingAsync(Ctx(), CancellationToken.None);
        await WaitUntilAsync(() => Volatile.Read(ref entered) == 1);
        Task dispose = h.Adapter.DisposeAsync().AsTask();

        Func<Task> act = () => call.WaitAsync(Guard);
        await act.Should().ThrowAsync<ObjectDisposedException>();
        await dispose.WaitAsync(Guard);
    }

    [Fact]
    public async Task OnBusStartingAsync_WhenPassiveProbeHangs_ThrowsTransportExceptionAfterProbeLimit()
    {
        await using Harness h = new();
        var hang = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        int entered = 0;
        h.Adapter.QueueExistsAsync = (_, _, _) =>
        {
            Interlocked.Increment(ref entered);
            return hang.Task;
        };

        try
        {
            Task call = h.Hook.OnBusStartingAsync(Ctx(), CancellationToken.None);
            await WaitUntilAsync(() => Volatile.Read(ref entered) == 1);
            h.Time.Advance(h.Options.DelayedRedeliveryConfirmTimeout);

            Func<Task> act = () => call.WaitAsync(Guard);
            await act.Should().ThrowAsync<BareWireTransportException>();
        }
        finally
        {
            hang.TrySetResult(true);
        }
    }

    [Fact]
    public async Task DisposeAsync_WhenProbeWasAbandoned_WaitsForItToFinish()
    {
        await using Harness h = new();
        var hang = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        int entered = 0;
        h.Adapter.QueueExistsAsync = (_, _, _) =>
        {
            Interlocked.Increment(ref entered);
            return hang.Task;
        };

        try
        {
            Task call = h.Hook.OnBusStartingAsync(Ctx(), CancellationToken.None);
            await WaitUntilAsync(() => Volatile.Read(ref entered) == 1);
            h.Time.Advance(h.Options.DelayedRedeliveryConfirmTimeout);
            Func<Task> act = () => call.WaitAsync(Guard);
            await act.Should().ThrowAsync<BareWireTransportException>();

            Task dispose = h.Adapter.DisposeAsync().AsTask();
            Func<Task> early = () => dispose.WaitAsync(TimeSpan.FromMilliseconds(100));
            await early.Should().ThrowAsync<TimeoutException>("dispose waits for the abandoned probe's channel clean-up");

            hang.SetResult(true);
            await dispose.WaitAsync(Guard);
        }
        finally
        {
            hang.TrySetResult(true);
        }
    }

    [Fact]
    public async Task DefaultQueueExistsAsync_WhenChannelCloseThrows_ReturnsProbeResult()
    {
        await using Harness h = new();
        h.ConfigureChannelClose = _ => Task.FromException(new IOException("channel close failed"));

        await h.Hook.OnBusStartingAsync(Ctx(), CancellationToken.None).WaitAsync(Guard);

        h.Channels.Should().HaveCount(2);
    }

    [Fact]
    public async Task DefaultQueueExistsAsync_WhenChannelCloseHangs_KeepsProbeResultAndDoesNotWaitForClose()
    {
        await using Harness h = new();
        var closeGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        h.ConfigureChannelClose = _ => closeGate.Task;

        try
        {
            // The queues exist; the hanging close must neither fail the start nor hold it up.
            await h.Hook.OnBusStartingAsync(Ctx(), CancellationToken.None).WaitAsync(Guard);

            h.Channels.Should().HaveCount(2);
        }
        finally
        {
            closeGate.TrySetResult();
        }
    }

    // ── Broker version ────────────────────────────────────────────────────────

    private static void DeclareNativeCascade(ITopologyConfigurator t)
    {
        t.DeclareQueue(
            "orders", durable: true, autoDelete: false,
            arguments: new Dictionary<string, object> { ["x-queue-type"] = "quorum" });
#pragma warning disable BWEXP0043
        t.DeclareDelayedRedelivery("orders", RabbitMqDelayedRedeliveryStrategy.NativeDeliveryTime, OneMinute);
#pragma warning restore BWEXP0043
    }

    private static TransportStartContext NativeCtx(TopologyDeclaration? topology) =>
        new(
            ["orders"],
            topology,
            new Dictionary<string, IReadOnlyList<TimeSpan>>(StringComparer.Ordinal) { ["orders"] = [OneMinute] });

    [Theory]
    [InlineData("4.3.9")]
    [InlineData("3.13.7")]
    [InlineData(null)]
    [InlineData("garbage")]
    public async Task OnBusStartingAsync_WhenNativeAndBrokerOlderThan44OrUnknown_Throws(string? brokerVersion)
    {
        await using Harness h = new(DeclareNativeCascade, brokerVersion: brokerVersion, declareCascade: false);

        Func<Task> act = () => h.Hook.OnBusStartingAsync(NativeCtx(h.Options.Topology), CancellationToken.None)
            .WaitAsync(Guard);

        BareWireConfigurationException ex = (await act.Should().ThrowAsync<BareWireConfigurationException>()).Which;
        ex.OptionName.Should().Be("RabbitMQ.ServerProperties.version");
        ex.OptionValue.Should().Be(brokerVersion is "4.3.9" or "3.13.7" ? brokerVersion : null);
        ex.ExpectedValue.Should().Contain("4.4");
    }

    [Theory]
    [InlineData("4.4.0")]
    [InlineData("4.10.1")]
    public async Task OnBusStartingAsync_WhenNativeAndBroker44OrNewer_Starts(string brokerVersion)
    {
        await using Harness h = new(DeclareNativeCascade, brokerVersion: brokerVersion, declareCascade: false);

        await h.Hook.OnBusStartingAsync(NativeCtx(h.Options.Topology), CancellationToken.None).WaitAsync(Guard);

        h.Names.Should().Equal(ConsumeName, PublishName);
    }

    [Fact]
    public async Task OnBusStartingAsync_WhenCascadeStrategyAndOldBroker_DoesNotCheckVersion()
    {
        await using Harness h = new(brokerVersion: "3.13.7");

        await h.Hook.OnBusStartingAsync(Ctx(h.Options.Topology), CancellationToken.None).WaitAsync(Guard);

        h.Names.Should().Equal(ConsumeName, PublishName);
    }

    // ── Warnings ──────────────────────────────────────────────────────────────

    [Fact]
    public async Task OnBusStartingAsync_WhenWarningsApply_LogsWarningsWithoutCredentials()
    {
        await using Harness h = new(t => t.DeclareQueue("orders"));

        await h.Hook.OnBusStartingAsync(Ctx(h.Options.Topology), CancellationToken.None).WaitAsync(Guard);

        LogEntry[] warnings = [.. h.Logger.Entries.Where(e => e.Level == LogLevel.Warning)];
        warnings.Should().NotBeEmpty();
        warnings.Should().Contain(e => e.Message.Contains("orders") && e.Message.Contains("classic"));
        h.Logger.Entries.Should().OnlyContain(e =>
            !e.Message.Contains("s3cret") && !e.Message.Contains("amqp://"));
    }

    // ── What a failed validation closes ───────────────────────────────────────

    [Fact]
    public async Task OnBusStartingAsync_WhenBrokerValidationFails_ClosesConnectionsOpenedByThisStart()
    {
        await using Harness h = new();
        h.PassiveFailures[FirstLevelQueue] = NotFound(FirstLevelQueue);
        h.Adapter.QueueExistsAsync = h.CountingProbe;

        Func<Task> act = () => h.Hook.OnBusStartingAsync(Ctx(), CancellationToken.None).WaitAsync(Guard);
        await act.Should().ThrowAsync<BareWireConfigurationException>();

        await h.CreatedFor(ConsumeName).Single().Received(1).DisposeAsync();
        await h.CreatedFor(PublishName).Single().Received(1).DisposeAsync();
    }

    [Fact]
    public async Task OnBusStartingAsync_WhenBrokerValidationFails_ClosesBothConnectionsInParallel()
    {
        var consumeCloseGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Harness h = null!;
        h = new Harness(open: (role, _, _) =>
        {
            IConnection connection = h.NewConnection(role);
            if (role == ConsumeName)
            {
                connection.CloseAsync(
                        Arg.Any<ushort>(), Arg.Any<string>(), Arg.Any<TimeSpan>(), Arg.Any<bool>(),
                        Arg.Any<CancellationToken>())
                    .Returns(consumeCloseGate.Task);
            }

            return Task.FromResult(connection);
        });
        await using Harness owned = h;
        owned.PassiveFailures[FirstLevelQueue] = NotFound(FirstLevelQueue);
        owned.Adapter.QueueExistsAsync = owned.CountingProbe;

        try
        {
            Task call = owned.Hook.OnBusStartingAsync(Ctx(), CancellationToken.None);

            // The publish close starts while the consume close is still pending.
            await WaitUntilAsync(() => owned.CreatedFor(PublishName).Length == 1
                && owned.CreatedFor(PublishName)[0].ReceivedCalls()
                    .Any(c => c.GetMethodInfo().Name == "CloseAsync"));
            call.IsCompleted.Should().BeFalse();

            consumeCloseGate.SetResult();
            Func<Task> act = () => call.WaitAsync(Guard);
            await act.Should().ThrowAsync<BareWireConfigurationException>();
        }
        finally
        {
            consumeCloseGate.TrySetResult();
        }
    }

    [Fact]
    public async Task OnBusStartingAsync_WhenBrokerValidationFails_KeepsConnectionsOpenedByAnotherCaller()
    {
        await using Harness h = new();
        await h.Hook.OnBusStartingAsync(new TransportStartContext([]), CancellationToken.None).WaitAsync(Guard);
        h.PassiveFailures[FirstLevelQueue] = NotFound(FirstLevelQueue);
        h.Adapter.QueueExistsAsync = h.CountingProbe;

        Func<Task> act = () => h.Hook.OnBusStartingAsync(Ctx(), CancellationToken.None).WaitAsync(Guard);
        await act.Should().ThrowAsync<BareWireConfigurationException>();

        h.Created.Should().HaveCount(2);
        h.Created.Should().OnlyContain(c => !WasClosedOrDisposed(c.Connection));
    }

    [Fact]
    public async Task OnBusStartingAsync_WhenPublishConnectionOpenedConcurrentlyByAnotherCaller_KeepsIt()
    {
        var publishGate = new TaskCompletionSource<IConnection>(TaskCreationOptions.RunContinuationsAsynchronously);
        Harness h = null!;
        h = new Harness(open: (role, _, _) =>
            role == PublishName ? publishGate.Task : Task.FromResult(h.NewConnection(role)));
        await using Harness owned = h;
        owned.PassiveFailures[FirstLevelQueue] = NotFound(FirstLevelQueue);
        owned.Adapter.QueueExistsAsync = owned.CountingProbe;

        try
        {
            // The advisory call holds the publish lock on a pending open; the validating call waits for it.
            Task advisory = owned.Hook.OnBusStartingAsync(new TransportStartContext([]), CancellationToken.None);
            await WaitUntilAsync(() => owned.CountOf(PublishName) == 1);
            Task validating = owned.Hook.OnBusStartingAsync(Ctx(), CancellationToken.None);

            IConnection publish = owned.NewConnection(PublishName);
            publishGate.SetResult(publish);

            await advisory.WaitAsync(Guard);
            Func<Task> act = () => validating.WaitAsync(Guard);
            await act.Should().ThrowAsync<BareWireConfigurationException>();

            WasClosedOrDisposed(publish).Should().BeFalse();
        }
        finally
        {
            publishGate.TrySetCanceled();
        }
    }

    [Fact]
    public async Task OnBusStartingAsync_WhenValidationFailureClosedPublishConnection_NextOpenIsAFirstOpenAgain()
    {
        var hang = new TaskCompletionSource<IConnection>(TaskCreationOptions.RunContinuationsAsynchronously);
        Harness h = null!;
        h = new Harness(open: (role, ordinal, _) =>
            role == PublishName && ordinal == 2 ? hang.Task : Task.FromResult(h.NewConnection(role)));
        await using Harness owned = h;
        owned.PassiveFailures[FirstLevelQueue] = NotFound(FirstLevelQueue);
        owned.Adapter.QueueExistsAsync = owned.CountingProbe;

        Func<Task> failing = () => owned.Hook.OnBusStartingAsync(Ctx(), CancellationToken.None).WaitAsync(Guard);
        await failing.Should().ThrowAsync<BareWireConfigurationException>();

        try
        {
            // No schedules: no validation. The publish open hangs; a first open is not bounded by the limit, a reopen is.
            Task second = owned.Hook.OnBusStartingAsync(new TransportStartContext(["orders"]), CancellationToken.None);
            await WaitUntilAsync(() => owned.CountOf(PublishName) == 2);
            owned.Time.Advance(owned.Options.DelayedRedeliveryConfirmTimeout);

            Func<Task> early = () => second.WaitAsync(TimeSpan.FromMilliseconds(100));
            await early.Should().ThrowAsync<TimeoutException>("the connection closed by the failure leaves no 'opened once' mark");

            hang.SetResult(owned.NewConnection(PublishName));
            await second.WaitAsync(Guard);
        }
        finally
        {
            hang.TrySetCanceled();
        }
    }
}
