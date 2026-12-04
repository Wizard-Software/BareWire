using System.Buffers;
using System.Collections.Concurrent;
using System.Threading.Channels;
using AwesomeAssertions;
using BareWire;
using BareWire.Abstractions;
using BareWire.Abstractions.Configuration;
using BareWire.Abstractions.Pipeline;
using BareWire.Abstractions.Serialization;
using BareWire.Abstractions.Transport;
using BareWire.Bus;
using BareWire.DelayedRedelivery;
using BareWire.FlowControl;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Xunit;

namespace BareWire.UnitTests.Core.Bus;

/// <summary>
/// Middleware registered through <see cref="IBusConfigurator.AddMiddleware{T}"/> must run for every received message
/// on every path of <see cref="ReceiveEndpointRunner"/>: outermost (before scoped DI middleware and retry), once per
/// message, in registration order.
/// </summary>
public sealed class ReceiveEndpointRunnerConfiguredMiddlewareTests
{
    [Fact]
    public async Task Receive_WhenConfiguredMiddlewareRegistered_InvokesItOnSequentialPath()
    {
        await using Harness h = Harness.Create(new Options());
        await h.StartAsync();
        await h.WriteAsync();

        await h.FirstSettlementAsync();

        h.Events.Should().Equal("cfg:first", "cfg:second", "consumer");
    }

    [Fact]
    public async Task Receive_WhenConfiguredMiddlewareRegistered_InvokesItOnOrderedPath()
    {
        await using Harness h = Harness.Create(new Options { Ordered = true });
        await h.StartAsync();
        await h.WriteAsync();

        await h.FirstSettlementAsync();

        h.Events.Should().Equal("cfg:first", "cfg:second", "consumer");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Receive_WhenConfiguredAndDiMiddlewareRegistered_RunsConfiguredFirstThenDiThenConsumer(bool ordered)
    {
        await using Harness h = Harness.Create(new Options { Ordered = ordered, DiMiddleware = true });
        await h.StartAsync();
        await h.WriteAsync();

        await h.FirstSettlementAsync();

        h.Events.Should().Equal("cfg:first", "cfg:second", "di", "consumer");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Receive_WhenConsumerRetries_InvokesConfiguredMiddlewareOncePerMessageNotPerAttempt(bool ordered)
    {
        await using Harness h = Harness.Create(new Options
        {
            Ordered = ordered,
            DiMiddleware = true,
            RetryCount = 2,
            FailingAttempts = 2,
        });
        await h.StartAsync();
        await h.WriteAsync();

        SettleRecord settled = await h.FirstSettlementAsync();

        settled.Action.Should().Be(SettlementAction.Ack);
        h.Events.Should().Equal("cfg:first", "cfg:second", "di", "consumer", "consumer", "consumer");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Receive_WhenConfiguredMiddlewareShortCircuits_SkipsConsumerAndRetry(bool ordered)
    {
        await using Harness h = Harness.Create(new Options { Ordered = ordered, ShortCircuitFirst = true, RetryCount = 2 });
        await h.StartAsync();
        await h.WriteAsync();

        await h.FirstSettlementAsync();

        h.Events.Should().Equal("cfg:first");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Receive_WhenDelayedRedeliveryEndpointFirstDelivery_InvokesConfiguredMiddlewareBeforeRetry(bool ordered)
    {
        await using Harness h = Harness.Create(new Options
        {
            Ordered = ordered,
            DelayedRedelivery = true,
            RetryCount = 1,
            FailingAttempts = int.MaxValue,
        });
        await h.StartAsync();
        await h.WriteAsync();

        SettleRecord settled = await h.FirstSettlementAsync();

        settled.Action.Should().Be(SettlementAction.Ack, "the stage redelivered the message");
        h.Events.Should().Equal("cfg:first", "cfg:second", "consumer", "consumer");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Receive_WhenDelayedRedeliveryEndpointRedeliveredCopy_InvokesConfiguredMiddlewareOnSingleAttemptChain(
        bool ordered)
    {
        await using Harness h = Harness.Create(new Options
        {
            Ordered = ordered,
            DelayedRedelivery = true,
            RetryCount = 3,
            FailingAttempts = int.MaxValue,
        });
        await h.StartAsync();
        await h.WriteAsync(redeliveryCount: "1");

        await h.FirstSettlementAsync();

        // A redelivered copy runs one in-process attempt: no endpoint retry, but the configured middleware still ran.
        h.Events.Should().Equal("cfg:first", "cfg:second", "consumer");
    }

    [Fact]
    public async Task Receive_WhenManyMessagesArrive_InvokesConfiguredMiddlewareForEachOne()
    {
        await using Harness h = Harness.Create(new Options());
        await h.StartAsync();
        for (int i = 0; i < 5; i++)
        {
            await h.WriteAsync();
        }

        await h.WaitForSettlementsAsync(5);

        h.Events.Count(e => e == "cfg:first").Should().Be(5);
        h.Events.Count(e => e == "consumer").Should().Be(5);
    }

    // ── Harness ──────────────────────────────────────────────────────────────────────────────

    private sealed class Options
    {
        public bool Ordered { get; init; }
        public bool DiMiddleware { get; init; }
        public bool DelayedRedelivery { get; init; }
        public bool ShortCircuitFirst { get; init; }
        public int RetryCount { get; init; }
        public int FailingAttempts { get; init; }
    }

    private sealed record SettleRecord(SettlementAction Action, string MessageId);

    private sealed class EventLog
    {
        private readonly ConcurrentQueue<string> _events = new();

        public int FailingAttempts { get; set; }

        private int _consumerCalls;

        public string[] Events => [.. _events];

        public void Add(string entry) => _events.Enqueue(entry);

        public bool NextConsumerCallFails() => Interlocked.Increment(ref _consumerCalls) <= FailingAttempts;
    }

    private sealed class LoggingMiddleware(string name, EventLog log, bool shortCircuit = false) : IMessageMiddleware
    {
        public Task InvokeAsync(MessageContext context, NextMiddleware nextMiddleware)
        {
            log.Add($"cfg:{name}");
            return shortCircuit ? Task.CompletedTask : nextMiddleware(context);
        }
    }

    private sealed class DiLoggingMiddleware(EventLog log) : IMessageMiddleware
    {
        public Task InvokeAsync(MessageContext context, NextMiddleware nextMiddleware)
        {
            log.Add("di");
            return nextMiddleware(context);
        }
    }

    private sealed class LoggingRawConsumer(EventLog log) : IRawConsumer
    {
        public Task ConsumeAsync(RawConsumeContext context)
        {
            log.Add("consumer");
            return log.NextConsumerCallFails()
                ? throw new InvalidOperationException("consumer-failure")
                : Task.CompletedTask;
        }
    }

    private sealed class OrderingByKey : IConsumerOrderingConfiguration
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

    private sealed class Harness : IAsyncDisposable
    {
        private readonly Channel<InboundMessage> _channel = Channel.CreateUnbounded<InboundMessage>();
        private readonly TaskCompletionSource _subscribed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly ConcurrentQueue<SettleRecord> _settlements = new();
        private readonly CancellationTokenSource _cts =
            CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        private readonly ServiceProvider _provider;
        private readonly ReceiveEndpointRunner _runner;
        private Task? _runTask;

        private Harness(Options options)
        {
            Log = new EventLog { FailingAttempts = options.FailingAttempts };

            ServiceCollection services = new();
            services.AddSingleton(Log);
            services.AddScoped<LoggingRawConsumer>();
            if (options.DiMiddleware)
            {
                services.AddScoped<IMessageMiddleware, DiLoggingMiddleware>();
            }

            _provider = services.BuildServiceProvider();

            ITransportAdapter adapter = options.DelayedRedelivery
                ? Substitute.For<ITransportAdapter, IDelayedRedeliveryTransport>()
                : Substitute.For<ITransportAdapter>();
            adapter.TransportName.Returns("configured-middleware-test");
            if (options.DelayedRedelivery)
            {
                adapter.Capabilities.Returns(TransportCapabilities.DelayedRedelivery);
                var transport = (IDelayedRedeliveryTransport)adapter;
                transport.MaxDelay.Returns(TimeSpan.FromDays(1));
#pragma warning disable CA2012 // The substitute's configuration call is not an awaited ValueTask.
                transport.RedeliverAsync(default!, default, default, default).ReturnsForAnyArgs(default(ValueTask));
#pragma warning restore CA2012
            }

            adapter.ConsumeAsync(Arg.Any<string>(), Arg.Any<FlowControlOptions>(), Arg.Any<CancellationToken>())
                .Returns(ci =>
                {
                    _subscribed.TrySetResult();
                    return _channel.Reader.ReadAllAsync(ci.ArgAt<CancellationToken>(2));
                });
            adapter.SettleAsync(Arg.Any<SettlementAction>(), Arg.Any<InboundMessage>(), Arg.Any<CancellationToken>())
                .Returns(ci =>
                {
                    SettleRecord record = new(ci.ArgAt<SettlementAction>(0), ci.ArgAt<InboundMessage>(1).MessageId);
                    _settlements.Enqueue(record);
                    _firstSettlement.TrySetResult(record);
                    return Task.CompletedTask;
                });

            EndpointBinding binding = new()
            {
                EndpointName = "configured-middleware-endpoint",
                PrefetchCount = 8,
                ConcurrentMessageLimit = 2,
                RetryCount = options.RetryCount,
                Ordering = options.Ordered ? new OrderingByKey() : null,
                Consumers = [],
                RawConsumers = [typeof(LoggingRawConsumer)],
            };

            DelayedRedeliveryPolicy? policy = null;
            if (options.DelayedRedelivery)
            {
                DelayedRedeliveryConfigurator configurator = new();
                configurator.Intervals(TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(5));
                policy = configurator.Build();
            }

            IMessageMiddleware[] configured =
            [
                new LoggingMiddleware("first", Log, options.ShortCircuitFirst),
                new LoggingMiddleware("second", Log),
            ];

            _runner = new ReceiveEndpointRunner(
                binding,
                adapter,
                Substitute.For<IDeserializerResolver>(),
                Substitute.For<IPublishEndpoint>(),
                Substitute.For<ISendEndpointProvider>(),
                _provider.GetRequiredService<IServiceScopeFactory>(),
                new FlowController(NullLogger<FlowController>.Instance),
                new NullInstrumentation(),
                NullLogger<ReceiveEndpointRunner>.Instance,
                timeProvider: new FakeTimeProvider(),
                delayedRedeliveryPolicy: policy,
                configuredMiddleware: configured);
        }

        private readonly TaskCompletionSource<SettleRecord> _firstSettlement =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal EventLog Log { get; }

        internal string[] Events => Log.Events;

        internal static Harness Create(Options options) => new(options);

        internal async Task StartAsync()
        {
            _runTask = _runner.RunAsync(_cts.Token);
            await _subscribed.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        }

        internal ValueTask WriteAsync(string? redeliveryCount = null)
        {
            Dictionary<string, string> headers = new(StringComparer.Ordinal) { ["key"] = "ordering-key" };
            if (redeliveryCount is not null)
            {
                headers[DelayedRedeliveryHeaders.Count] = redeliveryCount;
            }

            return _channel.Writer.WriteAsync(
                new InboundMessage(
                    messageId: Guid.NewGuid().ToString(),
                    headers: headers,
                    body: ReadOnlySequence<byte>.Empty,
                    deliveryTag: 1UL),
                _cts.Token);
        }

        internal Task<SettleRecord> FirstSettlementAsync() =>
            _firstSettlement.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);

        internal async Task WaitForSettlementsAsync(int count)
        {
            long deadline = Environment.TickCount64 + 10_000;
            while (_settlements.Count < count)
            {
                if (Environment.TickCount64 > deadline)
                {
                    throw new TimeoutException("Settlements were not reached.");
                }

                await Task.Delay(1, TestContext.Current.CancellationToken);
            }
        }

        public async ValueTask DisposeAsync()
        {
            _channel.Writer.TryComplete();
            await _cts.CancelAsync();
            if (_runTask is not null)
            {
                try
                {
                    await _runTask.WaitAsync(TimeSpan.FromSeconds(10));
                }
                catch (OperationCanceledException) when (_cts.IsCancellationRequested)
                {
                    // Expected: RunAsync observes the runner token on stop.
                }
            }

            _cts.Dispose();
            await _provider.DisposeAsync();
        }
    }
}
