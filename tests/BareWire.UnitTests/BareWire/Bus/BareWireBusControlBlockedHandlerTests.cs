using System.Buffers;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Threading.Channels;
using AwesomeAssertions;
using BareWire.Abstractions;
using BareWire.Abstractions.Configuration;
using BareWire.Abstractions.Serialization;
using BareWire.Abstractions.Topology;
using BareWire.Abstractions.Transport;
using BareWire.Bus;
using BareWire.Configuration;
using BareWire.FlowControl;
using BareWire.Pipeline;
using BareWire.Serialization;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace BareWire.UnitTests.Core.Bus;

/// <summary>
/// Stopping the bus while a handler runs: the stop waits for the handler, but not longer than the caller allows, and a
/// handler interrupted by the stop gives its message back.
/// </summary>
public sealed class BareWireBusControlBlockedHandlerTests
{
    private static readonly TimeSpan s_limit = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan s_stopAfter = TimeSpan.FromMilliseconds(300);

    public static MatrixTheoryData<bool, bool, bool> DrainsCallerCancelsAndOrdered =>
        new([false, true], [false, true], [false, true]);

    [Theory]
    [MemberData(nameof(DrainsCallerCancelsAndOrdered))]
    public async Task StopAsync_HandlerBlockedInPublishWithoutItsToken_StopsAtTheLimitAndRequeuesTheMessage(
        bool drains, bool callerCancels, bool ordered)
    {
        Scenario scenario = new() { Publishes = 2 };
        await using Harness h = await Harness.StartAsync(
            scenario, drains, ordered, drainTimeout: callerCancels ? TimeSpan.FromSeconds(60) : s_stopAfter);
        await h.BlockSendsAsync(); // the handler's first publish fills the channel, its second one waits
        await h.DeliverAsync();
        await scenario.PublishBlocked.WaitAsync(s_limit);

        using CancellationTokenSource stopToken = new();
        if (callerCancels)
            stopToken.CancelAfter(s_stopAfter);
        long start = Stopwatch.GetTimestamp();
        await h.Control.StopAsync(callerCancels ? stopToken.Token : CancellationToken.None).WaitAsync(s_limit);

        Stopwatch.GetElapsedTime(start).Should().BeGreaterThan(s_stopAfter * 0.8, "the handler gets its time first");
        h.Transport.Settlements.Should().Equal(SettlementAction.Requeue);
        scenario.Failure.Should().BeOfType<ChannelClosedException>();
        h.Logs.Should().NotContain(static l => l.Contains("dead-letter", StringComparison.OrdinalIgnoreCase));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StopAsync_HandlerFinishesWithinTheLimit_ItsPublishIsSentAndTheMessageAcknowledged(bool drains)
    {
        Scenario scenario = new() { Publishes = 1, WorkBeforePublish = TimeSpan.FromMilliseconds(300) };
        await using Harness h = await Harness.StartAsync(
            scenario, drains, ordered: false, drainTimeout: drains ? TimeSpan.FromMilliseconds(50) : s_limit);
        await h.DeliverAsync();
        await scenario.Started.WaitAsync(s_limit);

        using CancellationTokenSource stopToken = new(s_limit);
        await h.Control.StopAsync(stopToken.Token).WaitAsync(s_limit);

        h.Transport.Settlements.Should().Equal(SettlementAction.Ack);
        h.Transport.SentMessages.Should().Be(1);
    }

    [Fact]
    public async Task StopAsync_BlockedHandlerOfAnEndpointWithRetries_RequeuesTheMessageWithoutARetry()
    {
        Scenario scenario = new() { Publishes = 2 };
        await using Harness h = await Harness.StartAsync(
            scenario, drains: false, ordered: false, s_stopAfter, retryCount: 3);
        await h.BlockSendsAsync();
        await h.DeliverAsync();
        await scenario.PublishBlocked.WaitAsync(s_limit);

        await h.Control.StopAsync().WaitAsync(s_limit);

        h.Transport.Settlements.Should().Equal(SettlementAction.Requeue);
        scenario.Attempts.Should().Be(1);
    }

    [Fact]
    public async Task StopAsync_HandlerNeverEnds_StopsAfterTheLimitAndTheSettlementGrace()
    {
        Scenario scenario = new() { WorkBeforePublish = Timeout.InfiniteTimeSpan };
        await using Harness h = await Harness.StartAsync(
            scenario, drains: false, ordered: false, s_stopAfter, grace: TimeSpan.FromMilliseconds(100));
        await h.DeliverAsync();
        await scenario.Started.WaitAsync(s_limit);

        await h.Control.StopAsync().WaitAsync(s_limit);

        h.Transport.Settlements.Should().BeEmpty("the broker redelivers an unsettled message");
    }

    public static MatrixTheoryData<bool, bool> OrderedAndSynchronous => new([false, true], [false, true]);

    [Theory]
    [MemberData(nameof(OrderedAndSynchronous))]
    public async Task DisposeAsync_WithoutStop_RequeuesTheMessageOfABlockedHandlerAndStopsConsuming(
        bool ordered, bool synchronous)
    {
        // A host whose start fails disposes the bus without stopping it.
        Scenario scenario = new() { Publishes = 2, CleanupAfterFailure = TimeSpan.FromMilliseconds(200) };
        await using Harness h = await Harness.StartAsync(scenario, drains: false, ordered, s_stopAfter);
        await h.BlockSendsAsync();
        for (int i = 0; i < 3; i++)
            await h.DeliverAsync();
        await scenario.PublishBlocked.WaitAsync(s_limit);

        if (synchronous)
            h.Control.Dispose();
        else
            await h.Control.DisposeAsync();

        // The container closes the transport right after the bus, so the message must be back by now.
        h.Transport.Settlements.Should().HaveCount(h.Transport.TakenMessages)
            .And.OnlyContain(static a => a == SettlementAction.Requeue);
        if (!ordered) // an ordered lane still runs the messages it has already taken
            scenario.Attempts.Should().Be(1, "no further message reaches a handler that can no longer publish");
    }

    [Fact]
    public async Task DisposeAsync_WithoutStopAndHandlerNeverEnds_WaitsForTheGraceOnlyOnce()
    {
        TimeSpan grace = TimeSpan.FromMilliseconds(500);
        Scenario scenario = new() { WorkBeforePublish = Timeout.InfiniteTimeSpan };
        await using Harness h = await Harness.StartAsync(
            scenario, drains: false, ordered: false, s_stopAfter, grace: grace);
        await h.DeliverAsync();
        await scenario.Started.WaitAsync(s_limit);

        long start = Stopwatch.GetTimestamp();
        await h.Control.DisposeAsync().AsTask().WaitAsync(s_limit, TestContext.Current.CancellationToken);
        TimeSpan first = Stopwatch.GetElapsedTime(start);

        // A container disposes the bus once per service it is registered as.
        Task second = h.Control.DisposeAsync().AsTask();

        first.Should().BeGreaterThan(grace * 0.8);
        second.IsCompleted.Should().BeTrue("the handler has already had its time");
    }

    [Fact]
    public async Task StopAsync_CancellationCallbackOfAHandlerThrows_StillStopsTheBus()
    {
        Scenario scenario = new() { Publishes = 2, ThrowsOnCancellation = true };
        await using Harness h = await Harness.StartAsync(scenario, drains: false, ordered: false, s_stopAfter);
        await h.BlockSendsAsync();
        await h.DeliverAsync();
        await scenario.PublishBlocked.WaitAsync(s_limit);

        await h.Control.StopAsync().WaitAsync(s_limit);

        h.Transport.Settlements.Should().Equal(SettlementAction.Requeue);
        Func<Task> publish = () => h.Control.PublishRawAsync(new byte[4], "application/octet-stream");
        await publish.Should().ThrowAsync<ObjectDisposedException>();
    }

    [Fact]
    public async Task StopAsync_ConsumersHaveNotStartedYet_DrainsOnlyAfterTheyHave()
    {
        // The transport drains only queues somebody consumes, so a drain before that would drop accepted messages.
        using ManualResetEventSlim consumersMayStart = new();
        Scenario scenario = new();
        await using Harness h = await Harness.StartAsync(
            scenario, drains: true, ordered: false, s_limit, beforeConsume: consumersMayStart.Wait);
        DrainingTransport transport = (DrainingTransport)h.Transport;
        await h.DeliverAsync();

        Task stop = h.Control.StopAsync();
        await Task.Delay(100, TestContext.Current.CancellationToken);
        int drainsBeforeTheStart = transport.DrainCalls;
        consumersMayStart.Set();
        await stop.WaitAsync(s_limit, TestContext.Current.CancellationToken);

        drainsBeforeTheStart.Should().Be(0);
        transport.DrainCalls.Should().BePositive();
        transport.Settlements.Should().Equal(SettlementAction.Ack);
    }

    private sealed class Scenario
    {
        private readonly TaskCompletionSource _started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _publishBlocked = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public int Publishes { get; init; }

        public TimeSpan WorkBeforePublish { get; init; }

        public bool ThrowsOnCancellation { get; init; }

        public TimeSpan CleanupAfterFailure { get; init; }

        public Task Started => _started.Task;

        public Task PublishBlocked => _publishBlocked.Task;

        public Exception? Failure { get; private set; }

        public int Attempts { get; private set; }

        public async Task HandleAsync(IPublishEndpoint bus, CancellationToken cancellationToken)
        {
            Attempts++;
            if (ThrowsOnCancellation)
                cancellationToken.Register(static () => throw new InvalidOperationException("callback"));
            _started.TrySetResult();
            await Task.Delay(WorkBeforePublish, CancellationToken.None);
            try
            {
                for (int i = 0; i < Publishes; i++)
                {
                    // Deliberately without the token of the consume context.
                    Task publish = bus.PublishRawAsync(new byte[4], "application/octet-stream", CancellationToken.None);
                    if (!publish.IsCompleted)
                        _publishBlocked.TrySetResult();
                    await publish;
                }
            }
            catch (Exception ex)
            {
                Failure = ex;
                await Task.Delay(CleanupAfterFailure, CancellationToken.None);
                throw;
            }
        }
    }

    private sealed class ScenarioConsumer(Scenario scenario, IPublishEndpoint bus) : IRawConsumer
    {
        public Task ConsumeAsync(RawConsumeContext context) => scenario.HandleAsync(bus, context.CancellationToken);
    }

    private class DeliveringTransport : ITransportAdapter
    {
        private readonly Channel<InboundMessage> _inbound = Channel.CreateBounded<InboundMessage>(4);
        private readonly TaskCompletionSource _sendBlocked = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _unsettled;
        private int _sentMessages;
        private int _takenMessages;

        public bool BlockSends { get; set; }

        public Action? BeforeConsume { get; init; }

        public Task SendBlocked => _sendBlocked.Task;

        public ConcurrentQueue<SettlementAction> Settlements { get; } = new();

        public int SentMessages => Volatile.Read(ref _sentMessages);

        public int TakenMessages => Volatile.Read(ref _takenMessages);

        public string TransportName => "test";

        public TransportCapabilities Capabilities => TransportCapabilities.None;

        public ValueTask DeliverAsync(InboundMessage message)
        {
            Interlocked.Increment(ref _unsettled);
            return _inbound.Writer.WriteAsync(message);
        }

        public async Task<IReadOnlyList<SendResult>> SendBatchAsync(
            IReadOnlyList<OutboundMessage> messages, CancellationToken cancellationToken = default)
        {
            // A blocked broker: the send ends only when the bus gives up on it.
            if (BlockSends)
            {
                _sendBlocked.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            }

            Interlocked.Add(ref _sentMessages, messages.Count);
            return [.. messages.Select(static _ => new SendResult(true, 0UL))];
        }

        public async IAsyncEnumerable<InboundMessage> ConsumeAsync(
            string endpointName,
            FlowControlOptions flowControl,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            BeforeConsume?.Invoke();
            await foreach (InboundMessage message in _inbound.Reader.ReadAllAsync(cancellationToken))
            {
                Interlocked.Increment(ref _takenMessages);
                yield return message;
            }
        }

        public Task SettleAsync(
            SettlementAction action, InboundMessage message, CancellationToken cancellationToken = default)
        {
            Settlements.Enqueue(action);
            Interlocked.Decrement(ref _unsettled);
            return Task.CompletedTask;
        }

        public Task DeployTopologyAsync(TopologyDeclaration topology, CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        protected async Task WaitUntilSettledAsync(CancellationToken cancellationToken)
        {
            while (Volatile.Read(ref _unsettled) != 0)
                await Task.Delay(5, cancellationToken);
        }
    }

    private sealed class DrainingTransport : DeliveringTransport, IGracefulDrainTransport
    {
        private int _drainCalls;

        public int DrainCalls => Volatile.Read(ref _drainCalls);

        public Task DrainAsync(TimeSpan timeout, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _drainCalls);
            return WaitUntilSettledAsync(cancellationToken);
        }
    }

    private sealed class KeyOrdering : IConsumerOrderingConfiguration
    {
        public string? HeaderName => "key";

        public Delegate? Selector => null;

        public Type? SelectorMessageType => null;

        public bool UseCorrelationId => false;

        public int? Concurrency => null;

        public ConsumerOrderingStrategy Strategy => ConsumerOrderingStrategy.LocalPartitioned;

        public TransportAffinity TransportAffinity => TransportAffinity.None;

        public int MaxDeliveryAttempts => 0;
    }

    private sealed class CollectingLoggerFactory(ConcurrentQueue<string> messages) : ILoggerFactory, ILogger
    {
        public ILogger CreateLogger(string categoryName) => this;

        public void AddProvider(ILoggerProvider provider) { }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
            => messages.Enqueue(formatter(state, exception));

        public void Dispose() { }
    }

    private sealed class Harness(BareWireBusControl control, DeliveringTransport transport, ServiceProvider provider)
        : IAsyncDisposable
    {
        public BareWireBusControl Control => control;

        public DeliveringTransport Transport => transport;

        public ConcurrentQueue<string> Logs { get; private init; } = new();

        public static async Task<Harness> StartAsync(
            Scenario scenario,
            bool drains,
            bool ordered,
            TimeSpan drainTimeout,
            TimeSpan? grace = null,
            int retryCount = 0,
            Action? beforeConsume = null)
        {
            DeliveringTransport transport = drains
                ? new DrainingTransport { BeforeConsume = beforeConsume }
                : new DeliveringTransport { BeforeConsume = beforeConsume };
            FlowController flowController = new(NullLogger<FlowController>.Instance);
            IDeserializerResolver deserializers = Substitute.For<IDeserializerResolver>();
            BareWireBus bus = new(
                transport,
                new DefaultSerializerResolver(Substitute.For<IMessageSerializer>()),
                new MessagePipeline(
                    new MiddlewareChain([]),
                    deserializers,
                    NullLogger<MessagePipeline>.Instance,
                    new NullInstrumentation()),
                flowController,
                new PublishFlowControlOptions { MaxPendingPublishes = 1 },
                NullLogger<BareWireBus>.Instance,
                new NullInstrumentation(),
                shutdownDrainTimeout: TimeSpan.FromMilliseconds(200));

            ServiceCollection services = new();
            services.AddSingleton(scenario);
            services.AddSingleton<IPublishEndpoint>(bus);
            services.AddScoped<ScenarioConsumer>();
            ServiceProvider provider = services.BuildServiceProvider();

            ConcurrentQueue<string> logs = new();
            BareWireBusControl control = new(
                bus,
                transport,
                flowController,
                new BusConfigurator { HasInMemoryTransport = true },
                NullLogger<BareWireBusControl>.Instance,
                topology: null,
                endpointBindings:
                [
                    new EndpointBinding
                    {
                        EndpointName = "orders",
                        PrefetchCount = 4,
                        RetryCount = retryCount,
                        Ordering = ordered ? new KeyOrdering() : null,
                        Consumers = [],
                        RawConsumers = [typeof(ScenarioConsumer)],
                    },
                ],
                deserializerResolver: deserializers,
                scopeFactory: provider.GetRequiredService<IServiceScopeFactory>(),
                instrumentation: new NullInstrumentation(),
                loggerFactory: new CollectingLoggerFactory(logs),
                sagaDispatchers: [],
                shutdownOptions: new BusShutdownOptions
                {
                    DrainTimeout = drainTimeout,
                    InterruptedHandlerGrace = grace ?? s_limit,
                });
            await control.StartAsync();
            return new Harness(control, transport, provider) { Logs = logs };
        }

        // Leaves the publisher loop inside a send, so it takes nothing more from the channel.
        public async Task BlockSendsAsync()
        {
            transport.BlockSends = true;
            await control.PublishRawAsync(new byte[4], "application/octet-stream", CancellationToken.None);
            await transport.SendBlocked.WaitAsync(s_limit);
        }

        public ValueTask DeliverAsync()
            => transport.DeliverAsync(new InboundMessage(
                "message-1",
                new Dictionary<string, string> { ["key"] = "order-1" },
                ReadOnlySequence<byte>.Empty,
                deliveryTag: 1UL));

        public async ValueTask DisposeAsync()
        {
            await control.DisposeAsync();
            await provider.DisposeAsync();
        }
    }
}
