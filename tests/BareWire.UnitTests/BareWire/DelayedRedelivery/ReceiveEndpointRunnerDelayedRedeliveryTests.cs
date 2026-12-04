using System.Buffers;
using System.Collections.Concurrent;
using System.Threading.Channels;
using AwesomeAssertions;
using BareWire;
using BareWire.Abstractions;
using BareWire.Abstractions.Configuration;
using BareWire.Abstractions.Exceptions;
using BareWire.Abstractions.Pipeline;
using BareWire.Abstractions.Serialization;
using BareWire.Abstractions.Transport;
using BareWire.Bus;
using BareWire.DelayedRedelivery;
using BareWire.FlowControl;
using BareWire.UnitTests.Transport;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Xunit;

namespace BareWire.UnitTests.Core.DelayedRedelivery;

/// <summary>
/// Behaviour of <see cref="ReceiveEndpointRunner"/> on an endpoint with an active delayed redelivery stage, on both
/// the sequential path (ordering off) and the per-key path (ordering on): how the stage outcome maps onto the
/// settlement, which Items keys are written, which pipeline runs, and that an endpoint without the stage is untouched.
/// </summary>
public sealed class ReceiveEndpointRunnerDelayedRedeliveryTests
{
    private const string LostNoDlxFragment = "negatively acknowledged with no dead-letter";
    private const string DeadLetterFragment = "routed to dead-letter queue";
    private static readonly TimeSpan LevelOneDelay = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan LevelTwoDelay = TimeSpan.FromMinutes(5);

    // ── Mapping of the stage outcome onto the settlement ────────────────────────────────────────

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Failure_WhenRedeliverConfirms_SettlesAck(bool ordered)
    {
        await using Harness h = Harness.Create(new Options { Ordered = ordered });
        await h.StartAsync();
        await h.WriteAsync();

        SettleRecord settled = await h.FirstSettlementAsync();

        settled.Action.Should().Be(SettlementAction.Ack);
        Redelivery redelivery = h.Redeliveries.Should().ContainSingle().Subject;
        redelivery.Level.Should().Be(1);
        redelivery.Delay.Should().Be(LevelOneDelay);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Failure_WhenRedeliverRejected_SettlesReject(bool ordered)
    {
        await using Harness h = Harness.Create(new Options { Ordered = ordered, WithDlx = true });
        h.ThrowOnRedeliver(new DelayedRedeliveryRejectedException("endpoint", 1, "nack"));
        await h.StartAsync();
        await h.WriteAsync();

        SettleRecord settled = await h.FirstSettlementAsync();

        settled.Action.Should().Be(SettlementAction.Reject);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Failure_WhenRedeliverAmbiguous_SettlesRequeueAfterBackoff(bool ordered)
    {
        await using Harness h = Harness.Create(new Options { Ordered = ordered });
        h.ThrowOnRedeliver(new TimeoutException("broker"));
        await h.StartAsync();
        await h.WriteAsync();
        await h.Redelivered.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);

        await Task.Delay(50, TestContext.Current.CancellationToken);
        h.Settlements.Should().BeEmpty("the backoff has not elapsed");

        Task<SettleRecord> first = h.FirstSettlementAsync();
        await FakeTimePump.AdvanceUntilCompletedAsync(h.Time, first, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(10));

        (await first).Action.Should().Be(SettlementAction.Requeue);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Failure_WhenLevelsExhausted_SettlesNack(bool ordered)
    {
        await using Harness h = Harness.Create(new Options { Ordered = ordered, WithDlx = true });
        await h.StartAsync();
        await h.WriteAsync(count: "2");

        SettleRecord settled = await h.FirstSettlementAsync();

        settled.Action.Should().Be(SettlementAction.Nack);
        h.Redeliveries.Should().BeEmpty();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Failure_WhenStageTransportThrows_LoopKeepsRunningForNextMessage(bool ordered)
    {
        await using Harness h = Harness.Create(new Options { Ordered = ordered });
        h.ThrowOnRedeliverOnce(new TimeoutException("broker"));
        await h.StartAsync();
        await h.WriteAsync(messageId: "first");
        await h.WriteAsync(messageId: "second");

        await h.PumpUntilAsync(() => h.Settlements.Count >= 2);

        h.Settlements.Select(s => (s.MessageId, s.Action)).Should().Equal(
            ("first", SettlementAction.Requeue),
            ("second", SettlementAction.Ack));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StopAsync_WhileRedeliverWaitsForCapacity_CompletesAndRequeues(bool ordered)
    {
        await using Harness h = Harness.Create(new Options { Ordered = ordered });
        h.AwaitCancellationOnRedeliver();
        await h.StartAsync();
        await h.WriteAsync();
        await h.Redelivered.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);

        await h.StopAsync();

        SettleRecord settled = await h.FirstSettlementAsync();
        settled.Action.Should().Be(SettlementAction.Requeue);
        Redelivery redelivery = h.Redeliveries.Should().ContainSingle().Subject;
        redelivery.Token.CanBeCanceled.Should().BeTrue("the stage always receives the endpoint stop token");
        redelivery.Token.IsCancellationRequested.Should().BeTrue();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Failure_WhenInboxClaimActive_RedeliversToLevelOneWithoutPolicy(bool ordered)
    {
        await using Harness h = Harness.Create(new Options { Ordered = ordered, HandleOnlyArgumentException = true });
        h.Scenario.ExceptionFactory = () => new InboxClaimActiveException("m", "endpoint");
        await h.StartAsync();
        await h.WriteAsync();

        SettleRecord settled = await h.FirstSettlementAsync();

        settled.Action.Should().Be(SettlementAction.Ack);
        h.Redeliveries.Should().ContainSingle().Which.Level.Should().Be(1);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Failure_WhenInboxClaimActiveAtLevelTwo_CopiesToLevelTwoWithoutBump(bool ordered)
    {
        await using Harness h = Harness.Create(new Options { Ordered = ordered });
        h.Scenario.ExceptionFactory = () => new InboxClaimActiveException("m", "endpoint");
        await h.StartAsync();
        await h.WriteAsync(count: "2");

        SettleRecord settled = await h.FirstSettlementAsync();

        settled.Action.Should().Be(SettlementAction.Ack);
        Redelivery redelivery = h.Redeliveries.Should().ContainSingle().Subject;
        redelivery.Level.Should().Be(2);
        redelivery.Delay.Should().Be(LevelTwoDelay);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Failure_WhenInboxClaimActiveTenTimes_SettlesNackAndNeverRedelivers(bool ordered)
    {
        await using Harness h = Harness.Create(new Options { Ordered = ordered, WithDlx = true });
        h.Scenario.ExceptionFactory = () => new InboxClaimActiveException("m", "endpoint");
        await h.StartAsync();
        await h.WriteAsync(count: "1", deferrals: "10");

        SettleRecord settled = await h.FirstSettlementAsync();

        settled.Action.Should().Be(SettlementAction.Nack);
        h.Redeliveries.Should().BeEmpty();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Failure_WhenPolicyIgnoresException_SettlesNackWithoutRedeliver(bool ordered)
    {
        await using Harness h = Harness.Create(new Options { Ordered = ordered, WithDlx = true, IgnoreInvalidOperation = true });
        await h.StartAsync();
        await h.WriteAsync();

        SettleRecord settled = await h.FirstSettlementAsync();

        settled.Action.Should().Be(SettlementAction.Nack);
        h.Redeliveries.Should().BeEmpty();
    }

    // ── Poison contract (ordered path) ──────────────────────────────────────────────────────────

    [Fact]
    public async Task OrderedPath_PoisonByMaxDeliveryAttempts_IsParkedNotRedelivered()
    {
        await using Harness h = Harness.Create(
            new Options { Ordered = true, MaxDeliveryAttempts = 1, WithDlx = true, WithDurablePark = true });
        await h.StartAsync();
        await h.WriteAsync();

        await h.PumpUntilAsync(() => h.ParkCalls >= 1);
        await h.StopAsync();

        h.ParkCalls.Should().Be(1);
        h.Redeliveries.Should().BeEmpty("a poison head is parked by the ordered path, never cycled through the levels");
    }

    [Fact]
    public async Task OrderedPath_InboxClaimActiveOnParkingLane_IsDeferredNotParked()
    {
        await using Harness h = Harness.Create(
            new Options { Ordered = true, MaxDeliveryAttempts = 1, WithDlx = true, WithDurablePark = true });
        h.Scenario.ExceptionFactory = () => new InboxClaimActiveException("m", "endpoint");
        await h.StartAsync();
        await h.WriteAsync();

        SettleRecord settled = await h.FirstSettlementAsync();

        settled.Action.Should().Be(SettlementAction.Ack);
        h.Redeliveries.Should().ContainSingle();
        h.ParkCalls.Should().Be(0);
    }

    // ── Items keys and chain selection ──────────────────────────────────────────────────────────

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Endpoint_WithStage_WritesDelayedRedeliveryActiveKey(bool ordered)
    {
        await using Harness h = Harness.Create(new Options { Ordered = ordered, ObserveItems = true });
        await h.StartAsync();
        await h.WriteAsync();
        await h.FirstSettlementAsync();

        ItemsSnapshot snapshot = h.Scenario.Snapshots.Should().ContainSingle().Subject;
        snapshot.Items.Should().ContainKey(WellKnownItemKeys.DelayedRedeliveryActive).WhoseValue.Should().Be(true);
    }

    [Theory]
    [InlineData("BW-Redelivered", "true")]
    [InlineData("BW-RedeliveryCount", "2")]
    public async Task Endpoint_WithStage_RedeliveredSignal_WritesRedeliveredKey(string header, string value)
    {
        await using Harness h = Harness.Create(new Options { ObserveItems = true });
        await h.StartAsync();
        await h.WriteAsync(extraHeader: (header, value));
        await h.FirstSettlementAsync();

        ItemsSnapshot snapshot = h.Scenario.Snapshots.Should().ContainSingle().Subject;
        snapshot.Items.Should().ContainKey(WellKnownItemKeys.Redelivered).WhoseValue.Should().Be(true);
    }

    [Fact]
    public async Task Endpoint_WithStage_FirstDelivery_DoesNotWriteRedeliveredKey()
    {
        await using Harness h = Harness.Create(new Options { ObserveItems = true });
        await h.StartAsync();
        await h.WriteAsync();
        await h.FirstSettlementAsync();

        ItemsSnapshot snapshot = h.Scenario.Snapshots.Should().ContainSingle().Subject;
        snapshot.Items.Should().NotContainKey(WellKnownItemKeys.Redelivered);
        snapshot.Items.Should().NotContainKey("redelivery:single-attempt");
    }

    [Fact]
    public async Task Endpoint_WithoutStage_WritesNoRedeliveryKeysEvenWithSignals()
    {
        await using Harness h = Harness.Create(new Options { NoPolicy = true, ObserveItems = true, WithDlx = true });
        await h.StartAsync();
        await h.WriteAsync(extraHeader: ("BW-Redelivered", "true"), count: "1");
        await h.FirstSettlementAsync();

        ItemsSnapshot snapshot = h.Scenario.Snapshots.Should().ContainSingle().Subject;
        snapshot.HasItems.Should().BeFalse("an endpoint without the stage never allocates the Items dictionary");
        snapshot.Items.Should().BeEmpty();
        h.Runner.Stage.Should().BeNull();
    }

    [Fact]
    public async Task Endpoint_WithZeroLevelPolicy_BehavesAsWithoutStage()
    {
        await using Harness h = Harness.Create(new Options { ZeroLevelPolicy = true, ObserveItems = true, WithDlx = true });
        await h.StartAsync();
        await h.WriteAsync(extraHeader: ("BW-Redelivered", "true"));

        SettleRecord settled = await h.FirstSettlementAsync();

        settled.Action.Should().Be(SettlementAction.Nack);
        h.Scenario.Snapshots.Should().ContainSingle().Which.HasItems.Should().BeFalse();
        h.Runner.Stage.Should().BeNull();
        h.Redeliveries.Should().BeEmpty();
    }

    [Theory]
    [InlineData(false, 1)]
    [InlineData(true, 3)]
    public async Task RedeliveredCopy_RetryAttempts_FollowFullRetryEachCycle(bool full, int expectedAttempts)
    {
        await using Harness h = Harness.Create(new Options { RetryCount = 2, FullRetryEachCycle = full });
        await h.StartAsync();
        await h.WriteAsync(count: "1");

        await h.FirstSettlementAsync();

        h.Scenario.ConsumerCalls.Should().Be(expectedAttempts);
    }

    [Fact]
    public async Task FirstCycle_RunsFullInProcessRetry()
    {
        await using Harness h = Harness.Create(new Options { RetryCount = 2 });
        await h.StartAsync();
        await h.WriteAsync();

        await h.FirstSettlementAsync();

        h.Scenario.ConsumerCalls.Should().Be(3);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TypedConsumer_RedeliveredCopy_SkipsConsumerRetryAfterFirstCycle(bool full)
    {
        await using Harness h = Harness.Create(new Options { Typed = true, ConsumerRetry = 2, FullRetryEachCycle = full });
        await h.StartAsync();
        await h.WriteAsync(count: "1");

        await h.FirstSettlementAsync();

        h.Scenario.ConsumerCalls.Should().Be(full ? 3 : 1);
    }

    [Fact]
    public async Task TypedConsumer_FirstCycle_RunsConsumerRetry()
    {
        await using Harness h = Harness.Create(new Options { Typed = true, ConsumerRetry = 2 });
        await h.StartAsync();
        await h.WriteAsync();

        await h.FirstSettlementAsync();

        h.Scenario.ConsumerCalls.Should().Be(3);
    }

    [Fact]
    public async Task Endpoint_WithStage_DeadLetterLoggedOnceOnExhaustion()
    {
        await using Harness h = Harness.Create(new Options { WithDlx = true });
        await h.StartAsync();
        await h.WriteAsync(count: "2");
        await h.FirstSettlementAsync();
        await h.StopAsync();

        h.Logs.Count(l => l.Message.Contains(DeadLetterFragment, StringComparison.Ordinal)).Should().Be(1);
    }

    [Fact]
    public async Task Endpoint_WithStage_PipelineContainsNoDeadLetterMiddleware()
    {
        await using Harness h = Harness.Create(new Options());
        await h.StartAsync();
        await h.WriteAsync();
        (await h.FirstSettlementAsync()).Action.Should().Be(SettlementAction.Ack);
        await h.StopAsync();

        h.Logs.Should().NotContain(l => l.Message.Contains(DeadLetterFragment, StringComparison.Ordinal));
        h.Logs.Should().NotContain(l => l.Category == "BareWire.Pipeline.DeadLetterMiddleware");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DiMiddlewareException_GoesToLevelOne(bool ordered)
    {
        await using Harness h = Harness.Create(new Options { Ordered = ordered, ThrowingDiMiddleware = true });
        await h.StartAsync();
        await h.WriteAsync();

        SettleRecord settled = await h.FirstSettlementAsync();

        settled.Action.Should().Be(SettlementAction.Ack);
        h.Redeliveries.Should().ContainSingle().Which.Level.Should().Be(1);
        h.Scenario.ConsumerCalls.Should().Be(0);
    }

    [Fact]
    public async Task Endpoint_WithStage_ItemsKeysShareOneBoxedTrueAcrossMessages()
    {
        await using Harness h = Harness.Create(new Options { ObserveItems = true });
        await h.StartAsync();
        await h.WriteAsync(messageId: "a");
        await h.WriteAsync(messageId: "b");
        await h.PumpUntilAsync(() => h.Settlements.Count >= 2);

        object?[] values = [.. h.Scenario.Snapshots.Select(s => s.Items[WellKnownItemKeys.DelayedRedeliveryActive])];
        values.Should().HaveCount(2);
        ReferenceEquals(values[0], values[1]).Should().BeTrue();
    }

    // ── Message-lost warning (no dead-letter exchange) ──────────────────────────────────────────

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Failure_WhenRedeliverRejectedWithoutDlx_LogsMessageLost(bool ordered)
    {
        await using Harness h = Harness.Create(new Options { Ordered = ordered });
        h.ThrowOnRedeliver(new DelayedRedeliveryRejectedException("endpoint", 1, "nack"));
        await h.StartAsync();
        await h.WriteAsync();
        (await h.FirstSettlementAsync()).Action.Should().Be(SettlementAction.Reject);
        await h.StopAsync();

        h.Logs.Count(l => l.Message.Contains(LostNoDlxFragment, StringComparison.Ordinal)).Should().Be(1);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Failure_WhenLevelsExhaustedWithoutDlx_LogsMessageLost(bool ordered)
    {
        await using Harness h = Harness.Create(new Options { Ordered = ordered });
        await h.StartAsync();
        await h.WriteAsync(count: "2");
        (await h.FirstSettlementAsync()).Action.Should().Be(SettlementAction.Nack);
        await h.StopAsync();

        h.Logs.Count(l => l.Message.Contains(LostNoDlxFragment, StringComparison.Ordinal)).Should().Be(1);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Failure_WhenRedeliverRejectedWithDlx_DoesNotLogMessageLost(bool ordered)
    {
        await using Harness h = Harness.Create(new Options { Ordered = ordered, WithDlx = true });
        h.ThrowOnRedeliver(new DelayedRedeliveryRejectedException("endpoint", 1, "nack"));
        await h.StartAsync();
        await h.WriteAsync();
        await h.FirstSettlementAsync();
        await h.StopAsync();

        h.Logs.Should().NotContain(l => l.Message.Contains(LostNoDlxFragment, StringComparison.Ordinal));
    }

    [Fact]
    public async Task OrderedPath_PoisonWithoutDlx_DoesNotLogRunnerMessageLost()
    {
        await using Harness h = Harness.Create(new Options { Ordered = true, MaxDeliveryAttempts = 1 });
        await h.StartAsync();
        await h.WriteAsync();
        await h.FirstSettlementAsync();
        await h.StopAsync();

        h.Logs.Should().NotContain(l => l.Message.Contains(LostNoDlxFragment, StringComparison.Ordinal));
        h.Logs.Count(l => l.Message.Contains("permanently lost", StringComparison.Ordinal)).Should().Be(1);
    }

    [Fact]
    public async Task OrderedPath_WithoutStage_NackWithoutDlx_KeepsNoRunnerWarning()
    {
        await using Harness h = Harness.Create(new Options { Ordered = true, NoPolicy = true });
        await h.StartAsync();
        await h.WriteAsync();
        (await h.FirstSettlementAsync()).Action.Should().Be(SettlementAction.Nack);
        await h.StopAsync();

        h.Logs.Should().NotContain(l => l.Message.Contains(LostNoDlxFragment, StringComparison.Ordinal));
    }

    // ── Constructor guard ───────────────────────────────────────────────────────────────────────

    [Fact]
    public void Constructor_ActivePolicyWithoutCapableAdapter_Throws()
    {
        ITransportAdapter adapter = Substitute.For<ITransportAdapter>();
        adapter.Capabilities.Returns(TransportCapabilities.DelayedRedelivery);

        Action act = () => Harness.BuildRunner(adapter, Harness.BuildPolicy(new Options()));

        act.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void Constructor_ActivePolicyWithoutDelayedRedeliveryCapabilityFlag_Throws()
    {
        ITransportAdapter adapter = Substitute.For<ITransportAdapter, IDelayedRedeliveryTransport>();
        adapter.Capabilities.Returns(TransportCapabilities.None);

        Action act = () => Harness.BuildRunner(adapter, Harness.BuildPolicy(new Options()));

        act.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void Constructor_ActivePolicyWithoutCapabilityFlag_DoesNotReadMaxDelay()
    {
        ITransportAdapter adapter = Substitute.For<ITransportAdapter, IDelayedRedeliveryTransport>();
        adapter.Capabilities.Returns(TransportCapabilities.None);

        Action act = () => Harness.BuildRunner(adapter, Harness.BuildPolicy(new Options()));

        act.Should().Throw<ArgumentException>();
        _ = ((IDelayedRedeliveryTransport)adapter).DidNotReceive().MaxDelay;
    }

    [Fact]
    public void Constructor_ActivePolicyIntervalAboveTransportMaxDelay_Throws()
    {
        ITransportAdapter adapter = Substitute.For<ITransportAdapter, IDelayedRedeliveryTransport>();
        adapter.Capabilities.Returns(TransportCapabilities.DelayedRedelivery);
        ((IDelayedRedeliveryTransport)adapter).MaxDelay.Returns(TimeSpan.FromMinutes(2));

        Action act = () => Harness.BuildRunner(adapter, Harness.BuildPolicy(new Options()));

        act.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void Constructor_ActivePolicy_StageUsesSamePolicyInstance()
    {
        ITransportAdapter adapter = Harness.CapableAdapter();
        DelayedRedeliveryPolicy policy = Harness.BuildPolicy(new Options());

        ReceiveEndpointRunner runner = Harness.BuildRunner(adapter, policy);

        runner.Stage.Should().NotBeNull();
        runner.Stage!.Policy.Should().BeSameAs(policy);
    }

    [Fact]
    public void Constructor_NullPolicy_HasNoStage() =>
        Harness.BuildRunner(Substitute.For<ITransportAdapter>(), null).Stage.Should().BeNull();

    // ── Test doubles ────────────────────────────────────────────────────────────────────────────

    private sealed class Options
    {
        public bool Ordered { get; init; }
        public int MaxDeliveryAttempts { get; init; }
        public bool WithDlx { get; init; }
        public bool WithDurablePark { get; init; }
        public int RetryCount { get; init; }
        public bool FullRetryEachCycle { get; init; }
        public bool Typed { get; init; }
        public int ConsumerRetry { get; init; }
        public bool NoPolicy { get; init; }
        public bool ZeroLevelPolicy { get; init; }
        public bool ObserveItems { get; init; }
        public bool ThrowingDiMiddleware { get; init; }
        public bool IgnoreInvalidOperation { get; init; }
        public bool HandleOnlyArgumentException { get; init; }
    }

    private sealed record Probe(string CorrelationId);

    private sealed record ItemsSnapshot(bool HasItems, IReadOnlyDictionary<string, object?> Items);

    private sealed record Redelivery(string MessageId, int Level, TimeSpan Delay, CancellationToken Token);

    private sealed record SettleRecord(SettlementAction Action, string MessageId);

    private sealed record LogEntry(string Category, LogLevel Level, string Message);

    private sealed class Scenario
    {
        private readonly ConcurrentQueue<ItemsSnapshot> _snapshots = new();
        private int _consumerCalls;

        public Func<Exception> ExceptionFactory { get; set; } = static () => new InvalidOperationException("consumer-failure");

        public int ConsumerCalls => Volatile.Read(ref _consumerCalls);

        public ItemsSnapshot[] Snapshots => [.. _snapshots];

        public void CountCall() => Interlocked.Increment(ref _consumerCalls);

        public void Record(ItemsSnapshot snapshot) => _snapshots.Enqueue(snapshot);
    }

    private sealed class ScenarioRawConsumer(Scenario scenario) : IRawConsumer
    {
        public Task ConsumeAsync(RawConsumeContext context)
        {
            scenario.CountCall();
            throw scenario.ExceptionFactory();
        }
    }

    private sealed class ScenarioTypedConsumer(Scenario scenario) : IConsumer<Probe>
    {
        public Task ConsumeAsync(ConsumeContext<Probe> context)
        {
            scenario.CountCall();
            throw scenario.ExceptionFactory();
        }
    }

    private sealed class ObserverMiddleware(Scenario scenario) : IMessageMiddleware
    {
        public Task InvokeAsync(MessageContext context, NextMiddleware nextMiddleware)
        {
            bool hasItems = context.HasItems;
            Dictionary<string, object?> copy = [];
            if (hasItems)
            {
                foreach (KeyValuePair<string, object?> pair in context.Items)
                {
                    copy[pair.Key] = pair.Value;
                }
            }

            scenario.Record(new ItemsSnapshot(hasItems, copy));
            return nextMiddleware(context);
        }
    }

    private sealed class ThrowingDiMiddleware : IMessageMiddleware
    {
        public Task InvokeAsync(MessageContext context, NextMiddleware nextMiddleware) =>
            throw new InvalidOperationException("di-middleware-failure");
    }

    private sealed class Ordering(int maxDeliveryAttempts) : IConsumerOrderingConfiguration
    {
        public string? HeaderName => "key";
        public Delegate? Selector => null;
        public Type? SelectorMessageType => null;
        public bool UseCorrelationId => false;
        public int? Concurrency => null;
        public ConsumerOrderingStrategy Strategy => ConsumerOrderingStrategy.LocalPartitioned;
        public TransportAffinity TransportAffinity => TransportAffinity.None;
        public int MaxDeliveryAttempts => maxDeliveryAttempts;
    }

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
                => entries.Enqueue(new LogEntry(category, logLevel, formatter(state, exception)));
        }
    }

    private sealed class Harness : IAsyncDisposable
    {
        private readonly Channel<InboundMessage> _channel =
            Channel.CreateBounded<InboundMessage>(new BoundedChannelOptions(16) { SingleWriter = true });
        private readonly ConcurrentQueue<SettleRecord> _settlements = new();
        private readonly ConcurrentQueue<Redelivery> _redeliveries = new();
        private readonly TaskCompletionSource<SettleRecord> _firstSettlement =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _subscribed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly CancellationTokenSource _cts =
            CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        private readonly Lock _stopGate = new();
        private readonly RecordingLoggerFactory _loggerFactory = new();
        private readonly ServiceProvider _provider;
        private int _parkCalls;
        private int _redeliverCalls;
        private Func<int, CancellationToken, ValueTask> _behavior = static (_, _) => default;
        private Task? _runTask;
        private Task? _stopTask;

        private Harness(Options options)
        {
            Scenario = new Scenario();

            var services = new ServiceCollection();
            services.AddSingleton(Scenario);
            services.AddScoped<ScenarioRawConsumer>();
            services.AddScoped<ScenarioTypedConsumer>();
            if (options.ObserveItems)
            {
                services.AddScoped<IMessageMiddleware>(sp => new ObserverMiddleware(sp.GetRequiredService<Scenario>()));
            }

            if (options.ThrowingDiMiddleware)
            {
                services.AddScoped<IMessageMiddleware, ThrowingDiMiddleware>();
            }

            _provider = services.BuildServiceProvider();

            ITransportAdapter adapter = options.WithDurablePark
                ? Substitute.For<ITransportAdapter, IDelayedRedeliveryTransport, IDurableParkSettlement>()
                : Substitute.For<ITransportAdapter, IDelayedRedeliveryTransport>();
            adapter.TransportName.Returns("delayed-redelivery-test");
            adapter.Capabilities.Returns(TransportCapabilities.DelayedRedelivery);
            var transport = (IDelayedRedeliveryTransport)adapter;
            transport.MaxDelay.Returns(TimeSpan.FromDays(1));
#pragma warning disable CA2012 // The substitute's configuration call is not an awaited ValueTask.
            transport.RedeliverAsync(default!, default, default, default).ReturnsForAnyArgs(ci =>
            {
                int call = Interlocked.Increment(ref _redeliverCalls);
                _redeliveries.Enqueue(new Redelivery(
                    ci.ArgAt<InboundMessage>(0).MessageId,
                    ci.ArgAt<int>(1),
                    ci.ArgAt<TimeSpan>(2),
                    ci.ArgAt<CancellationToken>(3)));
                Redelivered.TrySetResult();
                return _behavior(call, ci.ArgAt<CancellationToken>(3));
            });
#pragma warning restore CA2012
            if (options.WithDurablePark)
            {
                ((IDurableParkSettlement)adapter)
                    .ParkHeadDurablyAsync(
                        Arg.Any<InboundMessage>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
                    .Returns(_ =>
                    {
                        Interlocked.Increment(ref _parkCalls);
                        return Task.FromResult(new DurableSettlementResult(true, null));
                    });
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
                    var record = new SettleRecord(ci.ArgAt<SettlementAction>(0), ci.ArgAt<InboundMessage>(1).MessageId);
                    _settlements.Enqueue(record);
                    _firstSettlement.TrySetResult(record);
                    return Task.CompletedTask;
                });

            IDeserializerResolver deserializerResolver = Substitute.For<IDeserializerResolver>();
            IMessageDeserializer deserializer = Substitute.For<IMessageDeserializer>();
            deserializer.ContentType.Returns("application/json");
            deserializer.Deserialize<Probe>(Arg.Any<ReadOnlySequence<byte>>()).Returns(new Probe("corr-1"));
            deserializerResolver.Resolve(Arg.Any<string?>()).Returns(deserializer);

            Typed = options.Typed;
            EndpointBinding binding = new()
            {
                EndpointName = "delayed-redelivery-endpoint",
                PrefetchCount = 8,
                ConcurrentMessageLimit = 2,
                RetryCount = options.RetryCount,
                Ordering = options.Ordered || options.MaxDeliveryAttempts > 0
                    ? new Ordering(options.MaxDeliveryAttempts)
                    : null,
                Consumers = options.Typed
                    ? [new ConsumerRegistration(
                        typeof(ScenarioTypedConsumer),
                        typeof(Probe),
                        ConfigureRetry: options.ConsumerRetry > 0
                            ? r => r.Interval(options.ConsumerRetry, TimeSpan.Zero)
                            : null)]
                    : [],
                RawConsumers = options.Typed ? [] : [typeof(ScenarioRawConsumer)],
                DeadLetterExchange = options.WithDlx ? "dlx" : null,
            };

            Runner = new ReceiveEndpointRunner(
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
                timeProvider: Time,
                delayedRedeliveryPolicy: options.NoPolicy ? null : BuildPolicy(options));
        }

        internal Scenario Scenario { get; }

        internal bool Typed { get; }

        internal ReceiveEndpointRunner Runner { get; }

        internal FakeTimeProvider Time { get; } = new();

        internal TaskCompletionSource Redelivered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal LogEntry[] Logs => _loggerFactory.Snapshot();

        internal Redelivery[] Redeliveries => [.. _redeliveries];

        internal ConcurrentQueue<SettleRecord> Settlements => _settlements;

        internal int ParkCalls => Volatile.Read(ref _parkCalls);

        internal static Harness Create(Options options) => new(options);

        internal static DelayedRedeliveryPolicy BuildPolicy(Options options)
        {
            DelayedRedeliveryConfigurator configurator = new();
            if (!options.ZeroLevelPolicy)
            {
                configurator.Intervals(LevelOneDelay, LevelTwoDelay);
            }

            if (options.FullRetryEachCycle)
            {
                configurator.FullRetryEachCycle();
            }

            if (options.IgnoreInvalidOperation)
            {
                configurator.Ignore<InvalidOperationException>();
            }

            if (options.HandleOnlyArgumentException)
            {
                configurator.Handle<ArgumentException>();
            }

            return configurator.Build();
        }

        internal static ITransportAdapter CapableAdapter()
        {
            ITransportAdapter adapter = Substitute.For<ITransportAdapter, IDelayedRedeliveryTransport>();
            adapter.Capabilities.Returns(TransportCapabilities.DelayedRedelivery);
            ((IDelayedRedeliveryTransport)adapter).MaxDelay.Returns(TimeSpan.FromDays(1));
            return adapter;
        }

        internal static ReceiveEndpointRunner BuildRunner(ITransportAdapter adapter, DelayedRedeliveryPolicy? policy)
        {
            var services = new ServiceCollection();
            ServiceProvider provider = services.BuildServiceProvider();
            return new ReceiveEndpointRunner(
                new EndpointBinding { EndpointName = "ctor-endpoint", Consumers = [], RawConsumers = [] },
                adapter,
                Substitute.For<IDeserializerResolver>(),
                Substitute.For<IPublishEndpoint>(),
                Substitute.For<ISendEndpointProvider>(),
                provider.GetRequiredService<IServiceScopeFactory>(),
                new FlowController(NullLogger<FlowController>.Instance),
                new NullInstrumentation(),
                NullLogger<ReceiveEndpointRunner>.Instance,
                delayedRedeliveryPolicy: policy);
        }

        internal void ThrowOnRedeliver(Exception exception) => _behavior = (_, _) => throw exception;

        internal void ThrowOnRedeliverOnce(Exception exception) =>
            _behavior = (call, _) => call == 1 ? throw exception : default;

        internal void AwaitCancellationOnRedeliver() =>
            _behavior = (_, ct) => new ValueTask(Task.Delay(Timeout.Infinite, ct));

        internal async Task StartAsync()
        {
            _runTask = Runner.RunAsync(_cts.Token);
            await _subscribed.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        }

        internal ValueTask WriteAsync(
            string? messageId = null,
            string? count = null,
            string? deferrals = null,
            (string Name, string Value)? extraHeader = null)
        {
            var headers = new Dictionary<string, string>(StringComparer.Ordinal) { ["key"] = "ordering-key" };
            if (Typed)
            {
                headers["BW-MessageType"] = nameof(Probe);
            }

            if (count is not null)
            {
                headers[DelayedRedeliveryHeaders.Count] = count;
            }

            if (deferrals is not null)
            {
                headers[DelayedRedeliveryHeaders.Deferrals] = deferrals;
            }

            if (extraHeader is { } extra)
            {
                headers[extra.Name] = extra.Value;
            }

            return _channel.Writer.WriteAsync(
                new InboundMessage(
                    messageId: messageId ?? Guid.NewGuid().ToString(),
                    headers: headers,
                    body: ReadOnlySequence<byte>.Empty,
                    deliveryTag: 1UL),
                _cts.Token);
        }

        internal Task<SettleRecord> FirstSettlementAsync() =>
            _firstSettlement.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);

        internal async Task PumpUntilAsync(Func<bool> condition)
        {
            long deadline = Environment.TickCount64 + 10_000;
            while (!condition())
            {
                if (Environment.TickCount64 > deadline)
                {
                    throw new TimeoutException("Condition was not reached.");
                }

                Time.Advance(TimeSpan.FromSeconds(1));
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
