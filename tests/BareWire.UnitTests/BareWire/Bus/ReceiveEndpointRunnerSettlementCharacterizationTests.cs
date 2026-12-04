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
using BareWire.FlowControl;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Xunit;

namespace BareWire.UnitTests.Core.Bus;

/// <summary>
/// Characterization tests that freeze how <see cref="ReceiveEndpointRunner"/> maps the outcome of the receive
/// pipeline to a <see cref="SettlementAction"/> on both the sequential path (ordering off) and the per-key path
/// (ordering on), which settlement token it uses on stop, and how DI middleware wraps the static chain.
/// These tests are green against the current implementation by design; they are a regression net.
/// </summary>
public sealed class ReceiveEndpointRunnerSettlementCharacterizationTests
{
    private const string SecretDetail = "characterization-secret-detail-5c1e";
    private const string OrderingKeyValue = "characterization-ordering-key-9d42";
    private const string RunnerCategory = "BareWire.Bus.ReceiveEndpointRunner";
    private const string DeadLetterCategory = "BareWire.Pipeline.DeadLetterMiddleware";
    private const string RetryCategory = "BareWire.Pipeline.RetryMiddleware";

    // ── Outcome mapping: Ack / Reject / Nack ────────────────────────────────────────────────────

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RunAsync_ConsumerSucceeds_SettlesAck(bool ordered)
    {
        var scenario = new SettlementScenario { Mode = ConsumerMode.Succeed };
        await using Harness h = Harness.Create(ordered, scenario);
        await h.StartAsync();
        await h.WriteAsync();

        SettleRecord settled = await h.FirstSettlementAsync();

        settled.Action.Should().Be(SettlementAction.Ack); // mutation-anchor:ack
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RunAsync_NoConsumerMatches_SettlesReject(bool ordered)
    {
        var scenario = new SettlementScenario { Mode = ConsumerMode.Succeed };
        await using Harness h = Harness.Create(ordered, scenario, withRawConsumer: false);
        await h.StartAsync();
        await h.WriteAsync();

        SettleRecord settled = await h.FirstSettlementAsync();

        settled.Action.Should().Be(SettlementAction.Reject);
        scenario.ConsumerCalls.Should().Be(0);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RunAsync_ConsumerThrows_SettlesNackAndInvokesDeadLetterMiddleware(bool ordered)
    {
        var scenario = new SettlementScenario { Mode = ConsumerMode.Throw };
        await using Harness h = Harness.Create(ordered, scenario);
        await h.StartAsync();
        await h.WriteAsync();

        SettleRecord settled = await h.FirstSettlementAsync();
        await h.StopAsync();

        settled.Action.Should().Be(SettlementAction.Nack);
        LogEntry[] logs = h.Logs;
        LogEntry[] deadLetter = [.. logs.Where(l => l.Category == DeadLetterCategory)];
        deadLetter.Should().ContainSingle();
        deadLetter[0].Level.Should().Be(LogLevel.Error);
        deadLetter[0].Message.Should().Contain("routed to dead-letter queue").And.Contain("InvalidOperationException");

        // Positive control: the runner's own logger is recorded, so the negative assertions below are not vacuous.
        logs.Where(l => l.Category == RunnerCategory && l.Level == LogLevel.Error).Should().ContainSingle();
        logs.Should().NotContain(l => l.Message.Contains(SecretDetail, StringComparison.Ordinal));
        if (ordered)
        {
            logs.Should().NotContain(l => l.Message.Contains(OrderingKeyValue, StringComparison.Ordinal));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RunAsync_ConsumerThrowsOperationCanceledWithoutCancellation_SettlesNackWithoutDeadLetterMiddleware(
        bool ordered)
    {
        var scenario = new SettlementScenario { Mode = ConsumerMode.ThrowOperationCanceled };
        await using Harness h = Harness.Create(ordered, scenario);
        await h.StartAsync();
        await h.WriteAsync();

        SettleRecord settled = await h.FirstSettlementAsync();
        await h.StopAsync();

        settled.Action.Should().Be(SettlementAction.Nack);
        LogEntry[] logs = h.Logs;
        logs.Should().NotContain(l => l.Category == DeadLetterCategory);
        logs.Where(l => l.Category == RunnerCategory && l.Level == LogLevel.Error).Should().ContainSingle();
    }

    // ── Stop: Requeue and the settlement budget token ───────────────────────────────────────────

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RunAsync_StopWhileConsumerObservesToken_SettlesRequeueWithNonCancellableToken(bool ordered)
    {
        var scenario = new SettlementScenario { Mode = ConsumerMode.BlockUntilCancelled };
        await using Harness h = Harness.Create(ordered, scenario);
        await h.StartAsync();
        await h.WriteAsync();
        await scenario.ConsumerStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));

        Task stop = h.StopAsync();
        SettleRecord settled = await h.FirstSettlementAsync();
        await stop;

        settled.Action.Should().Be(SettlementAction.Requeue);
        settled.CanBeCanceled.Should().BeFalse(); // mutation-anchor:requeue-token (CancellationToken.None)
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RunAsync_StopWhileConsumerIgnoresToken_SettlesAckWithLiveBudgetToken(bool ordered)
    {
        var scenario = new SettlementScenario { Mode = ConsumerMode.BlockUntilReleased };
        await using Harness h = Harness.Create(ordered, scenario);
        await h.StartAsync();
        await h.WriteAsync();
        await scenario.ConsumerStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));

        Task stop = h.StopAsync();
        scenario.Release.TrySetResult();
        SettleRecord settled = await h.FirstSettlementAsync();
        await stop;

        settled.Action.Should().Be(SettlementAction.Ack);
        settled.CanBeCanceled.Should().BeTrue();
        settled.WasCancelled.Should().BeFalse();
    }

    // ── DI middleware relative to the static chain (WrapDiMiddleware) ───────────────────────────

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RunAsync_TwoDiMiddlewares_RunFifoAroundStaticChainAndConsumer(bool ordered)
    {
        var scenario = new SettlementScenario { Mode = ConsumerMode.Succeed };
        await using Harness h = Harness.Create(ordered, scenario, registerMiddleware: s =>
        {
            s.AddScoped<IMessageMiddleware>(sp => new TraceDiMiddleware(sp.GetRequiredService<SettlementScenario>(), "mw-1"));
            s.AddScoped<IMessageMiddleware>(sp => new TraceDiMiddleware(sp.GetRequiredService<SettlementScenario>(), "mw-2"));
        });
        await h.StartAsync();
        await h.WriteAsync();

        (await h.FirstSettlementAsync()).Action.Should().Be(SettlementAction.Ack);

        scenario.TraceSnapshot().Should().Equal("mw-1", "mw-2", "consumer"); // mutation-anchor:fifo
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RunAsync_DiMiddlewareThrows_SettlesNackWithoutDeadLetterMiddleware(bool ordered)
    {
        var scenario = new SettlementScenario { Mode = ConsumerMode.Succeed };
        await using Harness h = Harness.Create(ordered, scenario, registerMiddleware: s =>
            s.AddScoped<IMessageMiddleware, ThrowingDiMiddleware>());
        await h.StartAsync();
        await h.WriteAsync();

        SettleRecord settled = await h.FirstSettlementAsync();
        await h.StopAsync();

        settled.Action.Should().Be(SettlementAction.Nack);
        scenario.TraceSnapshot().Should().NotContain("consumer");
        h.Logs.Should().NotContain(l => l.Category == DeadLetterCategory);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RunAsync_StaticChainExceptionPassesThroughDiMiddleware_SettlesNack(bool ordered)
    {
        var scenario = new SettlementScenario { Mode = ConsumerMode.Throw };
        await using Harness h = Harness.Create(ordered, scenario, registerMiddleware: s =>
            s.AddScoped<IMessageMiddleware>(sp => new TraceDiMiddleware(sp.GetRequiredService<SettlementScenario>(), "mw-1")));
        await h.StartAsync();
        await h.WriteAsync();

        SettleRecord settled = await h.FirstSettlementAsync();
        await h.StopAsync();

        settled.Action.Should().Be(SettlementAction.Nack);
        scenario.TraceSnapshot().Should().Equal("mw-1", "consumer", "mw-1:saw:InvalidOperationException");
        h.Logs.Where(l => l.Category == DeadLetterCategory && l.Level == LogLevel.Error).Should().ContainSingle();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RunAsync_RetryCountOne_DiMiddlewareWrapsAllRetryAttemptsOnce(bool ordered)
    {
        var scenario = new SettlementScenario { Mode = ConsumerMode.Throw };
        await using Harness h = Harness.Create(ordered, scenario, retryCount: 1, registerMiddleware: s =>
            s.AddScoped<IMessageMiddleware>(sp => new TraceDiMiddleware(sp.GetRequiredService<SettlementScenario>(), "mw-1")));
        await h.StartAsync();
        await h.WriteAsync();

        SettleRecord settled = await h.FirstSettlementAsync();
        await h.StopAsync();

        settled.Action.Should().Be(SettlementAction.Nack);
        scenario.ConsumerCalls.Should().Be(2);
        scenario.TraceSnapshot().Should().Equal("mw-1", "consumer", "consumer", "mw-1:saw:InvalidOperationException");
        LogEntry[] logs = h.Logs;
        logs.Where(l => l.Category == RetryCategory && l.Level == LogLevel.Warning)
            .Should().ContainSingle().Which.Message.Should().Contain("Retrying message");
        logs.Where(l => l.Category == RetryCategory && l.Level == LogLevel.Error)
            .Should().ContainSingle().Which.Message.Should().Contain("retries exhausted");
        logs.Count(l => l.Category == DeadLetterCategory && l.Level == LogLevel.Error).Should().Be(2);
    }

    // ── Test doubles ────────────────────────────────────────────────────────────────────────────

    private enum ConsumerMode
    {
        Succeed,
        Throw,
        ThrowOperationCanceled,
        BlockUntilCancelled,
        BlockUntilReleased,
    }

    // Behaviour switch read by the raw consumer; one instance per test (no static state).
    private sealed class SettlementScenario
    {
        private readonly List<string> _trace = [];
        private int _consumerCalls;

        public ConsumerMode Mode { get; init; }

        public TaskCompletionSource ConsumerStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public int ConsumerCalls => Volatile.Read(ref _consumerCalls);

        public void Append(string entry)
        {
            lock (_trace)
            {
                _trace.Add(entry);
            }
        }

        public string[] TraceSnapshot()
        {
            lock (_trace)
            {
                return [.. _trace];
            }
        }

        public void CountConsumerCall() => Interlocked.Increment(ref _consumerCalls);
    }

    private sealed class ScenarioRawConsumer(SettlementScenario scenario) : IRawConsumer
    {
        public async Task ConsumeAsync(RawConsumeContext context)
        {
            scenario.CountConsumerCall();
            scenario.Append("consumer");

            switch (scenario.Mode)
            {
                case ConsumerMode.Succeed:
                    return;
                case ConsumerMode.Throw:
                    throw new InvalidOperationException(SecretDetail);
                case ConsumerMode.ThrowOperationCanceled:
                    throw new OperationCanceledException();
                case ConsumerMode.BlockUntilCancelled:
                    scenario.ConsumerStarted.TrySetResult();
                    await Task.Delay(Timeout.Infinite, context.CancellationToken).ConfigureAwait(false);
                    return;
                case ConsumerMode.BlockUntilReleased:
                    scenario.ConsumerStarted.TrySetResult();
                    await scenario.Release.Task.ConfigureAwait(false);
                    return;
                default:
                    throw new ArgumentOutOfRangeException(nameof(context), scenario.Mode, "Unknown consumer mode.");
            }
        }
    }

    private sealed class TraceDiMiddleware(SettlementScenario scenario, string label) : IMessageMiddleware
    {
        public async Task InvokeAsync(MessageContext context, NextMiddleware nextMiddleware)
        {
            scenario.Append(label);
            try
            {
                await nextMiddleware(context).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                scenario.Append($"{label}:saw:{ex.GetType().Name}");
                throw;
            }
        }
    }

    private sealed class ThrowingDiMiddleware : IMessageMiddleware
    {
        public Task InvokeAsync(MessageContext context, NextMiddleware nextMiddleware)
            => throw new InvalidOperationException("di-middleware-failure");
    }

    private sealed record SettleRecord(SettlementAction Action, string MessageId, bool CanBeCanceled, bool WasCancelled);

    private sealed record LogEntry(string Category, LogLevel Level, string Message, Exception? Exception);

    private sealed class CharacterizationOrdering : IConsumerOrderingConfiguration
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

    // Records the formatted message and, in a separate field, the exception object.
    private sealed class RecordingLoggerFactory : ILoggerFactory
    {
        private readonly ConcurrentQueue<LogEntry> _entries = new();

        public LogEntry[] Snapshot() => [.. _entries];

        public ILogger CreateLogger(string categoryName) => new RecordingLogger(categoryName, _entries);

        public void AddProvider(ILoggerProvider provider)
        {
        }

        public void Dispose()
        {
        }

        private sealed class RecordingLogger(string category, ConcurrentQueue<LogEntry> entries) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state)
                where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(
                LogLevel logLevel,
                EventId eventId,
                TState state,
                Exception? exception,
                Func<TState, Exception?, string> formatter)
                => entries.Enqueue(new LogEntry(category, logLevel, formatter(state, exception), exception));
        }
    }

    private sealed class Harness : IAsyncDisposable
    {
        private readonly Channel<InboundMessage> _channel =
            Channel.CreateBounded<InboundMessage>(new BoundedChannelOptions(16) { SingleWriter = true });
        private readonly ConcurrentQueue<SettleRecord> _settlements = new();
        private readonly TaskCompletionSource<SettleRecord> _firstSettlement =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _subscribed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly CancellationTokenSource _cts =
            CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        private readonly Lock _stopGate = new();
        private readonly RecordingLoggerFactory _loggerFactory = new();
        private readonly SettlementScenario _scenario;
        private readonly ServiceProvider _provider;
        private readonly ReceiveEndpointRunner _runner;
        private Task? _runTask;
        private Task? _stopTask;

        private Harness(
            bool ordered,
            SettlementScenario scenario,
            bool withRawConsumer,
            int retryCount,
            Action<IServiceCollection>? registerMiddleware)
        {
            _scenario = scenario;

            var services = new ServiceCollection();
            services.AddSingleton(scenario);
            services.AddScoped<ScenarioRawConsumer>();
            registerMiddleware?.Invoke(services);
            _provider = services.BuildServiceProvider();

            ITransportAdapter adapter = Substitute.For<ITransportAdapter>();
            adapter.TransportName.Returns("characterization");
            adapter.ConsumeAsync(Arg.Any<string>(), Arg.Any<FlowControlOptions>(), Arg.Any<CancellationToken>())
                .Returns(ci =>
                {
                    _subscribed.TrySetResult();
                    return _channel.Reader.ReadAllAsync(ci.ArgAt<CancellationToken>(2));
                });
            adapter.SettleAsync(Arg.Any<SettlementAction>(), Arg.Any<InboundMessage>(), Arg.Any<CancellationToken>())
                .Returns(ci =>
                {
                    CancellationToken token = ci.ArgAt<CancellationToken>(2);
                    var record = new SettleRecord(
                        ci.ArgAt<SettlementAction>(0),
                        ci.ArgAt<InboundMessage>(1).MessageId,
                        token.CanBeCanceled,
                        token.IsCancellationRequested);
                    _settlements.Enqueue(record);
                    _firstSettlement.TrySetResult(record);
                    return Task.CompletedTask;
                });

            IDeserializerResolver deserializerResolver = Substitute.For<IDeserializerResolver>();
            deserializerResolver.Resolve(Arg.Any<string?>()).Returns(Substitute.For<IMessageDeserializer>());

            EndpointBinding binding = new()
            {
                EndpointName = "characterization-endpoint",
                PrefetchCount = 8,
                ConcurrentMessageLimit = 2,
                RetryCount = retryCount,
                Ordering = ordered ? new CharacterizationOrdering() : null,
                Consumers = [],
                RawConsumers = withRawConsumer ? [typeof(ScenarioRawConsumer)] : [],
            };

            _runner = new ReceiveEndpointRunner(
                binding,
                adapter,
                deserializerResolver,
                Substitute.For<IPublishEndpoint>(),
                Substitute.For<ISendEndpointProvider>(),
                _provider.GetRequiredService<IServiceScopeFactory>(),
                new FlowController(NullLogger<FlowController>.Instance),
                new NullInstrumentation(),
                _loggerFactory.CreateLogger<ReceiveEndpointRunner>(),
                loggerFactory: _loggerFactory,
                timeProvider: Time);
        }

        internal FakeTimeProvider Time { get; } = new();

        internal LogEntry[] Logs => _loggerFactory.Snapshot();

        internal static Harness Create(
            bool ordered,
            SettlementScenario scenario,
            bool withRawConsumer = true,
            int retryCount = 0,
            Action<IServiceCollection>? registerMiddleware = null)
            => new(ordered, scenario, withRawConsumer, retryCount, registerMiddleware);

        internal async Task StartAsync()
        {
            _runTask = _runner.RunAsync(_cts.Token);
            await _subscribed.Task.WaitAsync(TimeSpan.FromSeconds(10));
        }

        internal ValueTask WriteAsync()
        {
            var headers = new Dictionary<string, string>(StringComparer.Ordinal) { ["key"] = OrderingKeyValue };
            return _channel.Writer.WriteAsync(
                new InboundMessage(
                    messageId: Guid.NewGuid().ToString(),
                    headers: headers,
                    body: ReadOnlySequence<byte>.Empty,
                    deliveryTag: 1UL),
                _cts.Token);
        }

        internal Task<SettleRecord> FirstSettlementAsync()
            => _firstSettlement.Task.WaitAsync(TimeSpan.FromSeconds(10));

        // Memoized: every caller awaits the same stop, so a second caller never returns before the runner has ended.
        internal Task StopAsync()
        {
            lock (_stopGate)
            {
                return _stopTask ??= StopCoreAsync();
            }
        }

        public async ValueTask DisposeAsync()
        {
            _scenario.Release.TrySetResult();
            try
            {
                await StopAsync();
            }
            finally
            {
                _cts.Dispose();
                await _provider.DisposeAsync();
            }
        }

        private async Task StopCoreAsync()
        {
            _channel.Writer.TryComplete();
            await _cts.CancelAsync();
            if (_runTask is null)
            {
                return;
            }

            try
            {
                await _runTask.WaitAsync(TimeSpan.FromSeconds(10));
            }
            catch (OperationCanceledException) when (_cts.IsCancellationRequested)
            {
                // Expected: RunAsync observes the runner token on stop.
            }
        }
    }
}
