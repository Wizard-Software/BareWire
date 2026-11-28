using System.Buffers;
using System.Diagnostics;
using AwesomeAssertions;
using BareWire.Abstractions;
using BareWire.Abstractions.Exceptions;
using BareWire.Abstractions.Observability;
using BareWire.Abstractions.Pipeline;
using BareWire.Abstractions.Transport;
using BareWire.DelayedRedelivery;
using BareWire.UnitTests.Observability;
using BareWire.UnitTests.Transport;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Xunit;

namespace BareWire.UnitTests.Core.DelayedRedelivery;

/// <summary>
/// Instrumentation, span and log-level behaviour of <see cref="DelayedRedeliveryStage"/>. Listener tests register
/// listeners locally (<c>using var</c>) and the collection serializes them, so the "no listener" assertions hold.
/// </summary>
[Collection(ActivityListenerFixtureGroup.Name)]
public sealed class DelayedRedeliveryStageInstrumentationTests
{
    private static readonly TimeSpan LevelOneDelay = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan LevelTwoDelay = TimeSpan.FromMinutes(5);

    // ── Record* mapping ───────────────────────────────────────────────────────

    [Fact]
    public async Task SettleFailureAsync_WhenRedeliverConfirms_RecordsScheduledWithLevelAndErrorType()
    {
        Harness h = new();

        SettlementAction action = await h.SettleAsync(
            Harness.Message(count: "0"), new InvalidOperationException("x"), messageType: "OrderCreated");

        action.Should().Be(SettlementAction.Ack);
        h.Instrumentation.Received(1).RecordDelayedRedelivery(h.Endpoint, "OrderCreated", 1, nameof(InvalidOperationException));
        h.Instrumentation.DidNotReceiveWithAnyArgs().RecordDelayedRedeliveryExhausted(default!, default!, default!);
        h.Instrumentation.DidNotReceiveWithAnyArgs().RecordDelayedRedeliveryFailed(default!, default!);
        h.Instrumentation.DidNotReceiveWithAnyArgs().RecordDelayedRedeliveryDeferred(default!, default!);
    }

    [Fact]
    public async Task SettleFailureAsync_WhenLevelsExhausted_RecordsExhaustedWithErrorType()
    {
        Harness h = new();

        SettlementAction action = await h.SettleAsync(
            Harness.Message(count: "2"), new InvalidOperationException("x"), messageType: "OrderCreated");

        action.Should().Be(SettlementAction.Nack);
        h.Instrumentation.Received(1).RecordDelayedRedeliveryExhausted(h.Endpoint, "OrderCreated", nameof(InvalidOperationException));
        h.Instrumentation.DidNotReceiveWithAnyArgs().RecordDelayedRedelivery(default!, default!, default, default!);
    }

    [Fact]
    public async Task SettleFailureAsync_WhenDeferralLimitReached_RecordsExhaustedWithInboxClaimActive()
    {
        Harness h = new();

        SettlementAction action = await h.SettleAsync(
            Harness.Message(count: "1", deferrals: "10"),
            new InboxClaimActiveException("msg-1", h.Endpoint),
            messageType: "OrderCreated");

        action.Should().Be(SettlementAction.Nack);
        h.Instrumentation.Received(1).RecordDelayedRedeliveryExhausted(h.Endpoint, "OrderCreated", nameof(InboxClaimActiveException));
        h.Instrumentation.DidNotReceiveWithAnyArgs().RecordDelayedRedeliveryDeferred(default!, default!);
    }

    [Theory]
    [InlineData("0")]
    [InlineData("1")]
    public async Task SettleFailureAsync_WhenClaimActiveAndCopyConfirmed_RecordsByCounter(string count)
    {
        Harness h = new();

        SettlementAction action = await h.SettleAsync(
            Harness.Message(count: count),
            new InboxClaimActiveException("msg-1", h.Endpoint),
            messageType: "OrderCreated");

        action.Should().Be(SettlementAction.Ack);
        if (count == "0")
        {
            h.Instrumentation.Received(1).RecordDelayedRedelivery(h.Endpoint, "OrderCreated", 1, nameof(InboxClaimActiveException));
            h.Instrumentation.DidNotReceiveWithAnyArgs().RecordDelayedRedeliveryDeferred(default!, default!);
        }
        else
        {
            h.Instrumentation.Received(1).RecordDelayedRedeliveryDeferred(h.Endpoint, "inbox_claim_active");
            h.Instrumentation.DidNotReceiveWithAnyArgs().RecordDelayedRedelivery(default!, default!, default, default!);
        }
    }

    [Theory]
    [InlineData("confirm_nack", "confirm_nack")]
    [InlineData("returned", "returned")]
    [InlineData("delay_not_whole_seconds", "publish_error")]
    [InlineData("queue_name_too_long", "publish_error")]
    [InlineData("property_too_long", "publish_error")]
    [InlineData("headers_too_large", "publish_error")]
    [InlineData("weird", "publish_error")]
    public async Task SettleFailureAsync_WhenRejected_RecordsFailedWithMappedReason(string reason, string expected)
    {
        Harness h = new();
        h.ThrowOnRedeliver(new DelayedRedeliveryRejectedException(h.Endpoint, 1, reason));

        SettlementAction action = await h.SettleAsync(Harness.Message(), new InvalidOperationException("x"));

        action.Should().Be(SettlementAction.Reject);
        h.Instrumentation.Received(1).RecordDelayedRedeliveryFailed(h.Endpoint, expected);
        h.Instrumentation.DidNotReceiveWithAnyArgs().RecordDelayedRedelivery(default!, default!, default, default!);
    }

    [Fact]
    public async Task SettleFailureAsync_WhenAmbiguousTimeout_RecordsFailedTimeout()
    {
        Harness h = new();
        h.ThrowOnRedeliver(new TimeoutException("broker"));

        SettlementAction action = await h.SettleAndPumpAsync(Harness.Message(), new InvalidOperationException("x"));

        action.Should().Be(SettlementAction.Requeue);
        h.Instrumentation.Received(1).RecordDelayedRedeliveryFailed(h.Endpoint, "timeout");
    }

    [Fact]
    public async Task SettleFailureAsync_WhenAmbiguousTransportError_RecordsFailedChannelClosed()
    {
        Harness h = new();
        h.ThrowOnRedeliver(new BareWireTransportException("closed", "RabbitMQ", null));

        SettlementAction action = await h.SettleAndPumpAsync(Harness.Message(), new InvalidOperationException("x"));

        action.Should().Be(SettlementAction.Requeue);
        h.Instrumentation.Received(1).RecordDelayedRedeliveryFailed(h.Endpoint, "channel_closed");
    }

    [Fact]
    public async Task SettleFailureAsync_WhenAmbiguousUnknown_RecordsFailedPublishError()
    {
        Harness h = new();
        h.ThrowOnRedeliver(new IOException("io"));

        SettlementAction action = await h.SettleAndPumpAsync(Harness.Message(), new InvalidOperationException("x"));

        action.Should().Be(SettlementAction.Requeue);
        h.Instrumentation.Received(1).RecordDelayedRedeliveryFailed(h.Endpoint, "publish_error");
    }

    [Fact]
    public async Task SettleFailureAsync_WhenStopTokenFiresBeforeConfirm_RecordsFailedCapacityWaitCancelled()
    {
        Harness h = new();
        h.AwaitCancellationOnRedeliver();
        using CancellationTokenSource cts = new();

        Task<SettlementAction> task = h.SettleAsync(
            Harness.Message(), new InvalidOperationException("x"), stop: cts.Token).AsTask();
        await cts.CancelAsync();
        SettlementAction action = await task;

        action.Should().Be(SettlementAction.Requeue);
        h.Instrumentation.Received(1).RecordDelayedRedeliveryFailed(h.Endpoint, "capacity_wait_cancelled");
        h.Instrumentation.DidNotReceiveWithAnyArgs().RecordDelayedRedelivery(default!, default!, default, default!);
    }

    [Fact]
    public async Task SettleFailureAsync_WhenFilteredOut_RecordsNothing()
    {
        Harness h = new(configure: c => c.Ignore<ArgumentException>());

        SettlementAction action = await h.SettleAsync(Harness.Message(), new ArgumentException("x"));

        action.Should().Be(SettlementAction.Nack);
        h.Instrumentation.DidNotReceiveWithAnyArgs().RecordDelayedRedelivery(default!, default!, default, default!);
        h.Instrumentation.DidNotReceiveWithAnyArgs().RecordDelayedRedeliveryExhausted(default!, default!, default!);
        h.Instrumentation.DidNotReceiveWithAnyArgs().RecordDelayedRedeliveryFailed(default!, default!);
        h.Instrumentation.DidNotReceiveWithAnyArgs().RecordDelayedRedeliveryDeferred(default!, default!);
    }

    [Fact]
    public async Task SettleFailureAsync_WhenInstrumentationThrows_StillSettlesAndLogsWarning()
    {
        Harness h = new();
        h.Instrumentation
            .When(i => i.RecordDelayedRedelivery(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<int>(), Arg.Any<string>()))
            .Do(_ => throw new InvalidOperationException("boom"));
        Guid contextId = Guid.NewGuid();
        Guid correlation = Guid.NewGuid();

        SettlementAction action = await h.SettleAsync(
            Harness.Message(correlationId: correlation.ToString()),
            new InvalidOperationException("x"),
            contextMessageId: contextId);

        action.Should().Be(SettlementAction.Ack);
        LogEntry entry = h.Logger.Entries.Should()
            .ContainSingle(e => e.Level == LogLevel.Warning && e.Text.Contains("instrumentation failed")).Subject;
        entry.Text.Should().Contain(contextId.ToString()).And.Contain(correlation.ToString());
        entry.Text.Should().NotContain("boom");
    }

    // ── Log levels ────────────────────────────────────────────────────────────

    [Fact]
    public async Task SettleFailureAsync_WhenScheduled_LogsDebugScheduledEntry()
    {
        Harness h = new();

        await h.SettleAsync(Harness.Message(), new InvalidOperationException("x"));

        h.Logger.Entries.Should().ContainSingle(
            e => e.Level == LogLevel.Debug && e.Text.Contains("scheduled for delayed redelivery"));
        h.Logger.Entries.Should().NotContain(e => e.Level == LogLevel.Error);
    }

    [Fact]
    public async Task SettleFailureAsync_WhenDebugDisabled_WritesNoScheduledEntry()
    {
        Harness h = new(debugEnabled: false);

        SettlementAction action = await h.SettleAsync(Harness.Message(), new InvalidOperationException("x"));

        action.Should().Be(SettlementAction.Ack);
        h.Logger.Entries.Should().NotContain(e => e.Text.Contains("scheduled for delayed redelivery"));
    }

    [Fact]
    public async Task SettleFailureAsync_WhenDeadLettered_WritesSingleErrorDeadLetterLogWithoutMiddlewareTemplate()
    {
        Harness h = new();
        Guid contextId = Guid.NewGuid();
        Guid correlation = Guid.NewGuid();

        await h.SettleAsync(
            Harness.Message(count: "2", correlationId: correlation.ToString()),
            new InvalidOperationException("x"),
            contextMessageId: contextId);

        h.Logger.Entries.Should().NotContain(e => e.Text.Contains("routed to dead-letter queue due to"));
        LogEntry entry = h.Logger.Entries.Should()
            .ContainSingle(e => e.Text.Contains("routed to dead-letter queue by delayed redelivery")).Subject;
        entry.Level.Should().Be(LogLevel.Error);
        entry.Text.Should().Contain(h.Endpoint).And.Contain(contextId.ToString()).And.Contain(correlation.ToString());
    }

    // ── Span ──────────────────────────────────────────────────────────────────

    [Fact]
    public async Task SettleFailureAsync_WithListener_StartsDelayedRedeliverySpanAsSiblingWithLink()
    {
        Harness h = new();
        using TestSources sources = new();
        using ActivityListener listener = sources.CreateRecordingListener(h.Endpoint);

        ActivityContext remoteParent = new(
            ActivityTraceId.CreateRandom(), ActivitySpanId.CreateRandom(), ActivityTraceFlags.Recorded, isRemote: true);
        Activity consume = sources.Start("consume", remoteParent);
        consume.Stop();

        SettlementAction action = await h.SettleAsync(
            Harness.Message(), new InvalidOperationException("x"), consumeActivity: consume);

        action.Should().Be(SettlementAction.Ack);
        Activity span = sources.Stopped.Should().ContainSingle().Subject;
        span.OperationName.Should().Be("delayed_redelivery");
        span.Kind.Should().Be(ActivityKind.Internal);
        span.ParentSpanId.Should().Be(consume.ParentSpanId);
        span.TraceId.Should().Be(consume.TraceId);
        span.HasRemoteParent.Should().Be(consume.HasRemoteParent).And.BeTrue();
        span.Links.Should().ContainSingle().Which.Context.SpanId.Should().Be(consume.SpanId);
        span.GetTagItem("barewire.redelivery.level").Should().Be(1);
        span.TagObjects.Select(t => t.Key).Should().BeEquivalentTo(["messaging.destination", "barewire.redelivery.level"]);
        span.Events.Should().BeEmpty();
    }

    [Fact]
    public async Task SettleFailureAsync_WhenDeadLetteredWithListener_SetsErrorStatusWithoutDescription()
    {
        Harness h = new();
        using TestSources sources = new();
        using ActivityListener listener = sources.CreateRecordingListener(h.Endpoint);

        await h.SettleAsync(Harness.Message(count: "2"), new InvalidOperationException("secret text"));

        Activity span = sources.Stopped.Should().ContainSingle().Subject;
        span.Status.Should().Be(ActivityStatusCode.Error);
        span.StatusDescription.Should().BeNull();
        span.TagObjects.Select(t => t.Value?.ToString()).Should().NotContain(v => v != null && v.Contains("secret"));
    }

    [Fact]
    public async Task SettleFailureAsync_WithRootConsumeSpanAndAmbientActivity_StartsNewRootWhileRecording()
    {
        Harness h = new();
        using TestSources sources = new();
        using ActivityListener listener = sources.CreateRecordingListener(h.Endpoint);

        Activity ambient = sources.Start("ambient", default);
        Activity.Current = null;
        Activity consume = sources.Start("consume", default);
        consume.Stop();
        Activity.Current = ambient;

        Activity? captured = null;
        h.Instrumentation
            .When(i => i.RecordDelayedRedelivery(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<int>(), Arg.Any<string>()))
            .Do(_ => captured = Activity.Current);

        await h.SettleAsync(Harness.Message(), new InvalidOperationException("x"), consumeActivity: consume);

        Activity span = sources.Stopped.Should().ContainSingle().Subject;
        span.ParentSpanId.Should().Be(default(ActivitySpanId));
        span.TraceId.Should().NotBe(ambient.TraceId);
        captured.Should().BeSameAs(span);
        span.OperationName.Should().Be("delayed_redelivery");
        ambient.Stop();
    }

    [Fact]
    public void TryStopStage_WithRootConsumeSpanAndAmbientActivity_RestoresAmbientSynchronously()
    {
        using TestSources sources = new();
        using ActivityListener listener = sources.CreateRecordingListener("restore-endpoint");
        Activity ambient = sources.Start("ambient", default);
        Activity.Current = null;
        Activity consume = sources.Start("consume", default);
        consume.Stop();
        Activity.Current = ambient;

        Activity? stage = DelayedRedeliveryTelemetry.TryStartStage(
            "restore-endpoint", consume, NullLogger.Instance, Guid.NewGuid(), null, out Activity? previous, out bool captured);

        stage.Should().NotBeNull();
        captured.Should().BeTrue();
        Activity.Current.Should().BeSameAs(stage);

        DelayedRedeliveryTelemetry.TryStopStage(
            stage, previous, captured, NullLogger.Instance, "restore-endpoint", Guid.NewGuid(), null);

        Activity.Current.Should().BeSameAs(ambient);
        ambient.Stop();
    }

    [Fact]
    public void BoxedLevel_InAndOutOfCachedRange_ReturnsBoxedValue()
    {
        for (int level = 0; level <= DelayedRedeliveryStartupValidator.MaxLevels; level++)
        {
            object first = DelayedRedeliveryTelemetry.BoxedLevel(level);
            object second = DelayedRedeliveryTelemetry.BoxedLevel(level);
            first.Should().BeSameAs(second);
            ((int)first).Should().Be(level);
        }

        ((int)DelayedRedeliveryTelemetry.BoxedLevel(DelayedRedeliveryStartupValidator.MaxLevels + 1))
            .Should().Be(DelayedRedeliveryStartupValidator.MaxLevels + 1);
        ((int)DelayedRedeliveryTelemetry.BoxedLevel(-1)).Should().Be(-1);
    }

    [Theory]
    [InlineData("sample")]
    [InlineData("started")]
    [InlineData("stopped")]
    public async Task SettleFailureAsync_WhenListenerThrows_StillSettlesAndLogsInstrumentationFailed(string callback)
    {
        Harness h = new();
        using TestSources sources = new();
        using ActivityListener ambientListener = sources.CreateRecordingListener("unrelated-endpoint");
        Activity ambient = sources.Start("ambient", default);

        using ActivityListener throwing = new()
        {
            ShouldListenTo = static s => s.Name == DelayedRedeliveryTelemetry.SourceName,
            Sample = callback == "sample"
                ? (ref ActivityCreationOptions<ActivityContext> _) => throw new InvalidOperationException("sample")
                : static (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStarted = callback == "started" ? static _ => throw new InvalidOperationException("started") : null,
            ActivityStopped = callback == "stopped" ? static _ => throw new InvalidOperationException("stopped") : null,
        };
        ActivitySource.AddActivityListener(throwing);

        Activity? currentInRecord = null;
        Activity? currentBefore = Activity.Current;
        h.Instrumentation
            .When(i => i.RecordDelayedRedelivery(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<int>(), Arg.Any<string>()))
            .Do(_ => currentInRecord = Activity.Current);

        SettlementAction action = await h.SettleAsync(Harness.Message(count: "0"), new InvalidOperationException("x"));

        currentBefore.Should().BeSameAs(ambient);
        action.Should().Be(SettlementAction.Ack);
        h.Logger.Entries.Should().Contain(e => e.Level == LogLevel.Warning && e.Text.Contains("instrumentation failed"));
        h.Instrumentation.Received(1).RecordDelayedRedelivery(h.Endpoint, "unknown", 1, nameof(InvalidOperationException));
        if (callback == "stopped")
        {
            currentInRecord.Should().NotBeNull();
            currentInRecord!.OperationName.Should().Be("delayed_redelivery");
        }
        else
        {
            currentInRecord.Should().BeSameAs(ambient);
        }

        ambient.Stop();
    }

    [Fact]
    public void TryStopStage_WhenActivityStoppedThrows_RestoresAmbientAndLogs()
    {
        using TestSources sources = new();
        using ActivityListener ambientListener = sources.CreateRecordingListener("unrelated-endpoint");
        Activity ambient = sources.Start("ambient", default);
        Activity.Current = null;
        Activity consume = sources.Start("consume", default);
        consume.Stop();
        Activity.Current = ambient;

        using ActivityListener throwing = new()
        {
            ShouldListenTo = static s => s.Name == DelayedRedeliveryTelemetry.SourceName,
            Sample = static (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = static _ => throw new InvalidOperationException("stopped"),
        };
        ActivitySource.AddActivityListener(throwing);
        RecordingLogger logger = new(debugEnabled: true);

        Activity? stage = DelayedRedeliveryTelemetry.TryStartStage(
            "ep", consume, logger, Guid.NewGuid(), null, out Activity? previous, out bool captured);
        Action stop = () => DelayedRedeliveryTelemetry.TryStopStage(
            stage, previous, captured, logger, "ep", Guid.NewGuid(), null);

        stop.Should().NotThrow();
        logger.Entries.Should().Contain(e => e.Level == LogLevel.Warning && e.Text.Contains("instrumentation failed"));
        Activity.Current.Should().BeSameAs(ambient);
        ambient.Stop();
    }

    [Fact]
    public void TryStartStage_WithoutListeners_AllocatesNothing()
    {
        // No listener on "BareWire": listeners in this class live only inside the tests that use them.
        DelayedRedeliveryTelemetry.Source.HasListeners().Should().BeFalse();

        // A consume span needs no listener: a plain Activity can be started and stopped by hand.
        Activity consume = new("consume");
        consume.Start();
        consume.Stop();
        Guid messageId = Guid.NewGuid();
        Guid? correlationId = Guid.NewGuid();

        Activity? warm = DelayedRedeliveryTelemetry.TryStartStage(
            "ep", consume, NullLogger.Instance, messageId, correlationId, out _, out _);
        warm.Should().BeNull();

        long before = GC.GetAllocatedBytesForCurrentThread();
        Activity? stage = DelayedRedeliveryTelemetry.TryStartStage(
            "ep", consume, NullLogger.Instance, messageId, correlationId, out Activity? previous, out bool captured);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        stage.Should().BeNull();
        previous.Should().BeNull();
        captured.Should().BeFalse();
        allocated.Should().Be(0);
    }

    // ── Test infrastructure ───────────────────────────────────────────────────

    private sealed class TestSources : IDisposable
    {
        private readonly ActivitySource _source = new($"bw2113-{Guid.NewGuid():N}");
        private readonly List<ActivityListener> _listeners = [];
        private readonly List<Activity> _stopped = [];
        private ActivityListener? _testListener;

        internal IReadOnlyList<Activity> Stopped
        {
            get
            {
                lock (_stopped)
                {
                    return [.. _stopped];
                }
            }
        }

        // Records stopped "BareWire" spans of the given endpoint and makes the private test source produce activities.
        internal ActivityListener CreateRecordingListener(string endpoint)
        {
            ActivityListener listener = new()
            {
                ShouldListenTo = s => s.Name == DelayedRedeliveryTelemetry.SourceName || s.Name == _source.Name,
                Sample = static (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
                ActivityStopped = a =>
                {
                    if (a.OperationName == DelayedRedeliveryTelemetry.ActivityName
                        && Equals(a.GetTagItem(DelayedRedeliveryTelemetry.DestinationTag), endpoint))
                    {
                        lock (_stopped)
                        {
                            _stopped.Add(a);
                        }
                    }
                },
            };
            ActivitySource.AddActivityListener(listener);
            _listeners.Add(listener);
            _testListener ??= listener;
            return listener;
        }

        internal Activity Start(string name, ActivityContext parent)
        {
            if (_listeners.Count == 0)
            {
                CreateRecordingListener("none");
            }

            return _source.StartActivity(name, ActivityKind.Consumer, parent)
                ?? throw new InvalidOperationException("The test source produced no activity.");
        }

        public void Dispose()
        {
            foreach (ActivityListener listener in _listeners)
            {
                listener.Dispose();
            }

            _source.Dispose();
        }
    }

    private sealed class Harness
    {
        internal Harness(Action<DelayedRedeliveryConfigurator>? configure = null, bool debugEnabled = true)
        {
            Endpoint = $"instr-{Guid.NewGuid():N}";
            DelayedRedeliveryConfigurator configurator = new();
            configurator.Intervals(LevelOneDelay, LevelTwoDelay);
            configure?.Invoke(configurator);
            DelayedRedeliveryPolicy policy = configurator.Build();

            Transport = Substitute.For<IDelayedRedeliveryTransport>();
#pragma warning disable CA2012 // The substitute's configuration call is not an awaited ValueTask.
            Transport.RedeliverAsync(default!, default, default, default).ReturnsForAnyArgs(
                ci => _behavior(ci.ArgAt<CancellationToken>(3)));
#pragma warning restore CA2012
            Time = new FakeTimeProvider();
            Logger = new RecordingLogger(debugEnabled);
            Instrumentation = Substitute.For<IBareWireInstrumentation>();

            Sut = new DelayedRedeliveryStage(
                policy,
                Transport,
                Endpoint,
                static (_, _) => Task.CompletedTask,
                Logger,
                Time,
                Instrumentation);
        }

        internal string Endpoint { get; }

        internal IDelayedRedeliveryTransport Transport { get; }

        internal FakeTimeProvider Time { get; }

        internal RecordingLogger Logger { get; }

        internal IBareWireInstrumentation Instrumentation { get; }

        internal DelayedRedeliveryStage Sut { get; }

        private Func<CancellationToken, ValueTask> _behavior = static _ => default;

        internal void ThrowOnRedeliver(Exception exception) => _behavior = _ => throw exception;

        internal void AwaitCancellationOnRedeliver() =>
            _behavior = ct => new ValueTask(Task.Delay(Timeout.Infinite, ct));

        internal static InboundMessage Message(string? count = null, string? deferrals = null, string? correlationId = null)
        {
            Dictionary<string, string> headers = [];
            if (count is not null)
            {
                headers[DelayedRedeliveryHeaders.Count] = count;
            }

            if (deferrals is not null)
            {
                headers[DelayedRedeliveryHeaders.Deferrals] = deferrals;
            }

            if (correlationId is not null)
            {
                headers["correlation-id"] = correlationId;
            }

            return new InboundMessage("msg-1", headers, ReadOnlySequence<byte>.Empty, 1);
        }

        internal ValueTask<SettlementAction> SettleAsync(
            InboundMessage message,
            Exception exception,
            string messageType = "unknown",
            Activity? consumeActivity = null,
            Guid? contextMessageId = null,
            CancellationToken stop = default)
        {
            MessageContext context = new(
                contextMessageId ?? Guid.NewGuid(),
                message.Headers,
                ReadOnlySequence<byte>.Empty,
                Substitute.For<IServiceProvider>(),
                Endpoint);

            return Sut.SettleFailureAsync(message, context, exception, isPoison: false, messageType, consumeActivity, stop);
        }

        internal async Task<SettlementAction> SettleAndPumpAsync(InboundMessage message, Exception exception)
        {
            Task<SettlementAction> task = SettleAsync(message, exception).AsTask();
            await FakeTimePump.AdvanceUntilCompletedAsync(Time, task, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(10));
            return await task;
        }
    }

    private sealed record LogEntry(LogLevel Level, string Text);

    private sealed class RecordingLogger(bool debugEnabled) : ILogger
    {
        private readonly List<LogEntry> _entries = [];

        internal IReadOnlyList<LogEntry> Entries
        {
            get
            {
                lock (_entries)
                {
                    return [.. _entries];
                }
            }
        }

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => debugEnabled || logLevel > LogLevel.Debug;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            lock (_entries)
            {
                _entries.Add(new LogEntry(logLevel, formatter(state, exception)));
            }
        }
    }
}
