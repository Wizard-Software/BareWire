using System.Buffers;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Threading.Channels;
using AwesomeAssertions;
using BareWire;
using BareWire.Abstractions;
using BareWire.Abstractions.Configuration;
using BareWire.Abstractions.Observability;
using BareWire.Abstractions.Pipeline;
using BareWire.Abstractions.Serialization;
using BareWire.Abstractions.Transport;
using BareWire.Bus;
using BareWire.DelayedRedelivery;
using BareWire.FlowControl;
using BareWire.UnitTests.Observability;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Xunit;

namespace BareWire.UnitTests.Core.DelayedRedelivery;

/// <summary>
/// How <see cref="ReceiveEndpointRunner"/> hands instrumentation, the message type and the consume span to the
/// delayed redelivery stage, and that closing the consume span can never break the consume loop.
/// </summary>
[Collection(ActivityListenerFixtureGroup.Name)]
public sealed class ReceiveEndpointRunnerDelayedRedeliveryInstrumentationTests
{
    private const string MiddlewareDeadLetterFragment = "routed to dead-letter queue due to";
    private const string StageDeadLetterFragment = "routed to dead-letter queue by delayed redelivery";
    private const string StageSpanName = "delayed_redelivery";

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Failure_WithStage_ConsumeSpanStopsBeforeStageSpanStarts(bool ordered)
    {
        await using Harness h = Harness.Create(new Options { Ordered = ordered });
        await h.StartAsync();
        await h.WriteAsync();
        (await h.FirstSettlementAsync()).Should().Be(SettlementAction.Ack);
        await h.StopAsync();

        SpanEvent[] events = h.Instrumentation.Events;
        Activity consume = events.Where(e => e.Activity.Source == h.Instrumentation.ConsumeSource)
            .Select(e => e.Activity).Distinct().Should().ContainSingle().Subject;
        Activity stage = h.StageSpans().Should().ContainSingle().Subject;

        int consumeStop = Array.FindIndex(events, e => e.Activity == consume && !e.Started);
        int stageStart = Array.FindIndex(events, e => e.Activity == stage && e.Started);
        consumeStop.Should().BeGreaterThanOrEqualTo(0);
        stageStart.Should().BeGreaterThan(consumeStop, "the consume span ends before the stage span starts");

        consume.ParentSpanId.Should().NotBe(default(ActivitySpanId), "the consume span has an explicit remote parent");
        stage.ParentSpanId.Should().Be(consume.ParentSpanId);
        stage.TraceId.Should().Be(consume.TraceId);
        stage.HasRemoteParent.Should().BeTrue();
        stage.Links.Should().ContainSingle().Which.Context.SpanId.Should().Be(consume.SpanId);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Failure_WithStage_RecordsScheduledWithUnknownMessageType(bool ordered)
    {
        await using Harness h = Harness.Create(new Options { Ordered = ordered });
        await h.StartAsync();
        await h.WriteAsync();
        await h.FirstSettlementAsync();
        await h.StopAsync();

        h.Instrumentation.Calls.Should().ContainSingle(c => c.StartsWith("Scheduled|", StringComparison.Ordinal))
            .Which.Should().Be($"Scheduled|{h.Endpoint}|unknown|1|{nameof(InvalidOperationException)}");
    }

    [Fact]
    public async Task Failure_WithStageAndExhaustedLevels_WritesOneStageDeadLetterLogAndNoMiddlewareTemplate()
    {
        await using Harness h = Harness.Create(new Options { WithDlx = true });
        await h.StartAsync();
        await h.WriteAsync(count: "2");
        (await h.FirstSettlementAsync()).Should().Be(SettlementAction.Nack);
        await h.StopAsync();

        h.Logs.Should().NotContain(l => l.Message.Contains(MiddlewareDeadLetterFragment, StringComparison.Ordinal));
        h.Logs.Should().ContainSingle(l => l.Message.Contains(StageDeadLetterFragment, StringComparison.Ordinal))
            .Which.Level.Should().Be(LogLevel.Error);
        h.Instrumentation.Calls.Should().ContainSingle(c => c.StartsWith("Exhausted|", StringComparison.Ordinal))
            .Which.Should().Be($"Exhausted|{h.Endpoint}|unknown|{nameof(InvalidOperationException)}");
    }

    [Fact]
    public async Task Failure_WithoutStage_RecordsNoDelayedRedeliveryCallsAndStartsNoStageSpan()
    {
        await using Harness h = Harness.Create(new Options { NoPolicy = true, WithDlx = true });
        await h.StartAsync();
        await h.WriteAsync();
        (await h.FirstSettlementAsync()).Should().Be(SettlementAction.Nack);
        await h.StopAsync();

        h.Instrumentation.Calls.Should().BeEmpty();
        h.StageSpans().Should().BeEmpty();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Process_WhenConsumeActivityStopThrows_SettlesLogsWarningAndKeepsConsuming(bool withStage)
    {
        await using Harness h = Harness.Create(
            new Options { NoPolicy = !withStage, ConsumerSucceeds = true, ThrowOnConsumeStop = true });
        await h.StartAsync();
        string first = Guid.NewGuid().ToString();
        string second = Guid.NewGuid().ToString();
        await h.WriteAsync(messageId: first);
        await h.WriteAsync(messageId: second);

        await h.WaitForSettlementsAsync(2);
        await h.StopAsync();

        h.Settlements.Select(s => s.Action).Should().OnlyContain(a => a == SettlementAction.Ack);
        LogEntry[] warnings = [.. h.Logs.Where(
            l => l.Level == LogLevel.Warning
                 && l.Message.Contains("Stopping the consume activity", StringComparison.Ordinal))];
        warnings.Should().HaveCount(2);
        warnings.Should().Contain(l => l.Message.Contains(first, StringComparison.Ordinal));
        warnings.Should().Contain(l => l.Message.Contains(second, StringComparison.Ordinal));
        warnings.Should().OnlyContain(l => l.Message.Contains(nameof(InvalidOperationException), StringComparison.Ordinal));
        h.Logs.Should().NotContain(l => l.Message.Contains("Consume loop faulted", StringComparison.Ordinal));
    }

    // ── Test doubles ────────────────────────────────────────────────────────────────────────────

    private sealed class Options
    {
        public bool Ordered { get; init; }
        public bool WithDlx { get; init; }
        public bool NoPolicy { get; init; }
        public bool ConsumerSucceeds { get; init; }
        public bool ThrowOnConsumeStop { get; init; }
    }

    private sealed record SpanEvent(bool Started, Activity Activity);

    private sealed record SettleRecord(SettlementAction Action, string MessageId);

    private sealed record LogEntry(LogLevel Level, string Message);

    private sealed class RawConsumer(bool succeeds) : IRawConsumer
    {
        public Task ConsumeAsync(RawConsumeContext context) =>
            succeeds ? Task.CompletedTask : throw new InvalidOperationException("consumer-failure");
    }

    /// <summary>
    /// Starts the consume span from a private source under an explicit remote parent and records every
    /// delayed redelivery call; owns the listener over the private source and the <c>BareWire</c> source.
    /// </summary>
    private sealed class RecordingInstrumentation : IBareWireInstrumentation, IDisposable
    {
        private readonly ConcurrentQueue<string> _calls = new();
        private readonly ConcurrentQueue<SpanEvent> _events = new();
        private readonly ActivityListener _listener;

        public RecordingInstrumentation(bool throwOnConsumeStop)
        {
            ConsumeSource = new ActivitySource($"bw2113b-consume-{Guid.NewGuid():N}");
            _listener = new ActivityListener
            {
                ShouldListenTo = source => source == ConsumeSource || source.Name == DelayedRedeliveryTelemetry.SourceName,
                Sample = static (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
                ActivityStarted = activity => _events.Enqueue(new SpanEvent(true, activity)),
                ActivityStopped = activity =>
                {
                    _events.Enqueue(new SpanEvent(false, activity));
                    if (throwOnConsumeStop && activity.Source == ConsumeSource)
                    {
                        throw new InvalidOperationException("listener-failure");
                    }
                },
            };
            ActivitySource.AddActivityListener(_listener);
        }

        internal ActivitySource ConsumeSource { get; }

        internal string[] Calls => [.. _calls];

        internal SpanEvent[] Events => [.. _events];

        public Activity? StartConsumeActivity(
            string messageType, string endpoint, Guid messageId, IReadOnlyDictionary<string, string> headers)
        {
            ActivityContext parent = new(
                ActivityTraceId.CreateRandom(), ActivitySpanId.CreateRandom(), ActivityTraceFlags.Recorded, isRemote: true);
            Activity? activity = ConsumeSource.StartActivity("consume", ActivityKind.Consumer, parent);
            activity?.SetTag(DelayedRedeliveryTelemetry.DestinationTag, endpoint);
            return activity;
        }

        public void RecordDelayedRedelivery(string endpoint, string messageType, int level, string errorType) =>
            _calls.Enqueue(string.Create(CultureInfo.InvariantCulture, $"Scheduled|{endpoint}|{messageType}|{level}|{errorType}"));

        public void RecordDelayedRedeliveryExhausted(string endpoint, string messageType, string errorType) =>
            _calls.Enqueue($"Exhausted|{endpoint}|{messageType}|{errorType}");

        public void RecordDelayedRedeliveryFailed(string endpoint, string reason) =>
            _calls.Enqueue($"Failed|{endpoint}|{reason}");

        public void RecordDelayedRedeliveryDeferred(string endpoint, string reason) =>
            _calls.Enqueue($"Deferred|{endpoint}|{reason}");

        public void Dispose()
        {
            _listener.Dispose();
            ConsumeSource.Dispose();
        }

        public Activity? StartPublishActivity(string messageType, string destination, Guid messageId) => null;

        public Activity? StartSagaTransitionActivity(string sagaType, string stateFrom, string stateTo, Guid correlationId) => null;

        public void RecordPublish(string endpoint, string messageType, int messageSize)
        {
        }

        public void RecordConsume(string endpoint, string messageType, double durationMs, int messageSize)
        {
        }

        public void RecordFailure(string endpoint, string messageType, string errorType)
        {
        }

        public void RecordRetryAttempt(string endpoint, string messageType, string errorType)
        {
        }

        public void RecordDeadLetter(string endpoint, string messageType)
        {
        }

        public void RecordInflight(string endpoint, string messageType, int delta, int bytesDelta)
        {
        }

        public void RecordPublishPending(string endpoint, int delta)
        {
        }

        public void RecordPublishRejected(string endpoint, string messageType)
        {
        }

        public void InjectTraceContext(Activity? activity, IDictionary<string, string> headers)
        {
        }

        public Activity? ExtractTraceContext(IReadOnlyDictionary<string, string> headers, string operationName) => null;
    }

    private sealed class RecordingLoggerFactory : ILoggerFactory
    {
        private readonly ConcurrentQueue<LogEntry> _entries = new();

        public LogEntry[] Snapshot() => [.. _entries];

        public ILogger CreateLogger(string categoryName) => new RecordingLogger(_entries);

        public void AddProvider(ILoggerProvider provider)
        {
        }

        public void Dispose()
        {
        }

        private sealed class RecordingLogger(ConcurrentQueue<LogEntry> entries) : ILogger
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
                => entries.Enqueue(new LogEntry(logLevel, formatter(state, exception)));
        }
    }

    private sealed class Ordering : IConsumerOrderingConfiguration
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
        private readonly Channel<InboundMessage> _channel =
            Channel.CreateBounded<InboundMessage>(new BoundedChannelOptions(16) { SingleWriter = true });
        private readonly ConcurrentQueue<SettleRecord> _settlements = new();
        private readonly TaskCompletionSource<SettlementAction> _firstSettlement =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _subscribed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly CancellationTokenSource _cts =
            CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        private readonly Lock _stopGate = new();
        private readonly RecordingLoggerFactory _loggerFactory = new();
        private readonly ServiceProvider _provider;
        private Task? _runTask;
        private Task? _stopTask;

        private Harness(Options options)
        {
            Endpoint = $"instr-runner-{Guid.NewGuid():N}";
            Instrumentation = new RecordingInstrumentation(options.ThrowOnConsumeStop);

            var services = new ServiceCollection();
            services.AddScoped(_ => new RawConsumer(options.ConsumerSucceeds));
            _provider = services.BuildServiceProvider();

            ITransportAdapter adapter = Substitute.For<ITransportAdapter, IDelayedRedeliveryTransport>();
            adapter.TransportName.Returns("delayed-redelivery-instrumentation-test");
            adapter.Capabilities.Returns(TransportCapabilities.DelayedRedelivery);
            var transport = (IDelayedRedeliveryTransport)adapter;
            transport.MaxDelay.Returns(TimeSpan.FromDays(1));
#pragma warning disable CA2012 // The substitute's configuration call is not an awaited ValueTask.
            transport.RedeliverAsync(default!, default, default, default).ReturnsForAnyArgs(_ => default(ValueTask));
#pragma warning restore CA2012
            adapter.ConsumeAsync(Arg.Any<string>(), Arg.Any<FlowControlOptions>(), Arg.Any<CancellationToken>())
                .Returns(ci =>
                {
                    _subscribed.TrySetResult();
                    return _channel.Reader.ReadAllAsync(ci.ArgAt<CancellationToken>(2));
                });
            adapter.SettleAsync(Arg.Any<SettlementAction>(), Arg.Any<InboundMessage>(), Arg.Any<CancellationToken>())
                .Returns(ci =>
                {
                    var record = new SettleRecord(ci.ArgAt<SettlementAction>(0), ci.ArgAt<InboundMessage>(1).MessageId);
                    _settlements.Enqueue(record);
                    _firstSettlement.TrySetResult(record.Action);
                    return Task.CompletedTask;
                });

            EndpointBinding binding = new()
            {
                EndpointName = Endpoint,
                PrefetchCount = 8,
                ConcurrentMessageLimit = 2,
                Ordering = options.Ordered ? new Ordering() : null,
                Consumers = [],
                RawConsumers = [typeof(RawConsumer)],
                DeadLetterExchange = options.WithDlx ? "dlx" : null,
            };

            DelayedRedeliveryConfigurator configurator = new();
            configurator.Intervals(TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(5));

            Runner = new ReceiveEndpointRunner(
                binding,
                adapter,
                Substitute.For<IDeserializerResolver>(),
                Substitute.For<IPublishEndpoint>(),
                Substitute.For<ISendEndpointProvider>(),
                _provider.GetRequiredService<IServiceScopeFactory>(),
                new FlowController(NullLogger<FlowController>.Instance),
                Instrumentation,
                _loggerFactory.CreateLogger<ReceiveEndpointRunner>(),
                loggerFactory: _loggerFactory,
                delayedRedeliveryPolicy: options.NoPolicy ? null : configurator.Build());
        }

        internal string Endpoint { get; }

        internal RecordingInstrumentation Instrumentation { get; }

        internal ReceiveEndpointRunner Runner { get; }

        internal LogEntry[] Logs => _loggerFactory.Snapshot();

        internal SettleRecord[] Settlements => [.. _settlements];

        internal static Harness Create(Options options) => new(options);

        internal Activity[] StageSpans() =>
        [
            .. Instrumentation.Events
                .Where(e => e.Started
                            && e.Activity.OperationName == StageSpanName
                            && e.Activity.GetTagItem(DelayedRedeliveryTelemetry.DestinationTag) as string == Endpoint)
                .Select(e => e.Activity),
        ];

        internal async Task StartAsync()
        {
            _runTask = Runner.RunAsync(_cts.Token);
            await _subscribed.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        }

        internal ValueTask WriteAsync(string? messageId = null, string? count = null)
        {
            var headers = new Dictionary<string, string>(StringComparer.Ordinal) { ["key"] = "ordering-key" };
            if (count is not null)
            {
                headers[DelayedRedeliveryHeaders.Count] = count;
            }

            return _channel.Writer.WriteAsync(
                new InboundMessage(
                    messageId: messageId ?? Guid.NewGuid().ToString(),
                    headers: headers,
                    body: ReadOnlySequence<byte>.Empty,
                    deliveryTag: 1UL),
                _cts.Token);
        }

        internal Task<SettlementAction> FirstSettlementAsync() =>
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

        internal Task StopAsync()
        {
            lock (_stopGate)
            {
                return _stopTask ??= StopCoreAsync();
            }
        }

        public async ValueTask DisposeAsync()
        {
            try
            {
                await StopAsync();
            }
            finally
            {
                _cts.Dispose();
                Instrumentation.Dispose();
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
