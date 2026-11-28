using System.Buffers;
using AwesomeAssertions;
using BareWire.Abstractions;
using BareWire.Abstractions.Exceptions;
using BareWire.Abstractions.Pipeline;
using BareWire.Abstractions.Transport;
using BareWire.DelayedRedelivery;
using BareWire.UnitTests.Transport;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Xunit;

namespace BareWire.UnitTests.Core.DelayedRedelivery;

public sealed class DelayedRedeliveryStageTests
{
    private const string Endpoint = "orders";
    private static readonly TimeSpan LevelOneDelay = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan LevelTwoDelay = TimeSpan.FromMinutes(5);

    public static TheoryData<Exception> DeserializationFailures() => new()
    {
        new BareWireSerializationException("bad payload", "application/json"),
        new InvalidOperationException("wrapper", new BareWireSerializationException("bad payload", "application/json")),
        new AggregateException(new BareWireSerializationException("bad payload", "application/json")),
    };

    // ── Happy path ────────────────────────────────────────────────────────────

    [Fact]
    public async Task SettleFailureAsync_WhenRedeliverCompletes_ReturnsAckAndUsesNextLevel()
    {
        Harness h = new();
        h.Confirm();

        SettlementAction action = await h.SettleAsync(Harness.Message(), new InvalidOperationException("x"));

        action.Should().Be(SettlementAction.Ack);
        await h.Transport.Received(1).RedeliverAsync(
            Arg.Any<InboundMessage>(), 1, LevelOneDelay, Arg.Any<CancellationToken>());
        h.Sut.AmbiguousStreak.Should().Be(0);
        h.DeadLetterCalls.Should().Be(0);
    }

    [Fact]
    public async Task SettleFailureAsync_WhenCountHeaderIsOne_UsesLevelTwo()
    {
        Harness h = new();

        SettlementAction action = await h.SettleAsync(
            Harness.Message(count: "1"), new InvalidOperationException("x"));

        action.Should().Be(SettlementAction.Ack);
        await h.Transport.Received(1).RedeliverAsync(
            Arg.Any<InboundMessage>(), 2, LevelTwoDelay, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task SettleFailureAsync_PassesStopTokenToRedeliverAsync()
    {
        Harness h = new();
        using CancellationTokenSource cts = new();

        await h.SettleAsync(Harness.Message(), new InvalidOperationException("x"), stop: cts.Token);

        await h.Transport.Received(1).RedeliverAsync(
            Arg.Any<InboundMessage>(), Arg.Any<int>(), Arg.Any<TimeSpan>(), cts.Token);
    }

    // ── Rejection ─────────────────────────────────────────────────────────────

    [Fact]
    public async Task SettleFailureAsync_WhenRejected_ReturnsRejectAndInvokesDeadLetterOnce()
    {
        Harness h = new();
        h.ThrowOnRedeliver(new DelayedRedeliveryRejectedException(Endpoint, 1, "nack"));

        SettlementAction action = await h.SettleAsync(Harness.Message(), new InvalidOperationException("x"));

        action.Should().Be(SettlementAction.Reject);
        h.DeadLetterCalls.Should().Be(1);
        h.Logger.Entries.Should().Contain(e => e.Level == LogLevel.Error);
    }

    // ── Ambiguous outcome and backoff ─────────────────────────────────────────

    [Fact]
    public async Task SettleFailureAsync_WhenAmbiguous_WaitsBackoffThenReturnsRequeue()
    {
        Harness h = new();
        h.ThrowAmbiguous();

        Task<SettlementAction> task = h.SettleAsync(Harness.Message(), new InvalidOperationException("x")).AsTask();
        await Task.Delay(50, TestContext.Current.CancellationToken);
        task.IsCompleted.Should().BeFalse("the backoff has not elapsed");

        h.Time.Advance(TimeSpan.FromSeconds(1));
        await Task.Delay(20, TestContext.Current.CancellationToken);
        task.IsCompleted.Should().BeFalse("the first backoff is two seconds");

        await FakeTimePump.AdvanceUntilCompletedAsync(h.Time, task, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(10));
        (await task).Should().Be(SettlementAction.Requeue);
        h.Logger.Entries.Should().Contain(e => e.Level == LogLevel.Warning);
    }

    [Fact]
    public async Task SettleFailureAsync_ConsecutiveAmbiguous_BackoffDoublesAndSaturatesAtThirtySeconds()
    {
        Harness h = new();
        h.ThrowAmbiguous();
        int[] expectedSeconds = [2, 4, 8, 16, 30, 30];

        foreach (int expected in expectedSeconds)
        {
            DateTimeOffset before = h.Time.GetUtcNow();
            Task<SettlementAction> task = h.SettleAsync(Harness.Message(), new InvalidOperationException("x")).AsTask();
            await FakeTimePump.AdvanceUntilCompletedAsync(
                h.Time, task, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(10));

            (h.Time.GetUtcNow() - before).Should().BeCloseTo(TimeSpan.FromSeconds(expected), TimeSpan.FromSeconds(1));
            (await task).Should().Be(SettlementAction.Requeue);
        }

        h.Sut.AmbiguousStreak.Should().Be(DelayedRedeliveryStage.MaxBackoffExponent);
    }

    [Fact]
    public async Task SettleFailureAsync_AfterConfirm_ResetsBackoffStreak()
    {
        Harness h = new();
        h.ThrowAmbiguous();
        Task<SettlementAction> first = h.SettleAsync(Harness.Message(), new InvalidOperationException("x")).AsTask();
        await FakeTimePump.AdvanceUntilCompletedAsync(h.Time, first, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(10));
        h.Sut.AmbiguousStreak.Should().Be(1);

        h.Confirm();
        SettlementAction action = await h.SettleAsync(Harness.Message(), new InvalidOperationException("x"));

        action.Should().Be(SettlementAction.Ack);
        h.Sut.AmbiguousStreak.Should().Be(0);
    }

    [Fact]
    public async Task SettleFailureAsync_WhenStopDuringBackoff_ReturnsRequeueImmediately()
    {
        Harness h = new();
        h.ThrowAmbiguous();
        using CancellationTokenSource cts = new();

        Task<SettlementAction> task = h.SettleAsync(Harness.Message(), new InvalidOperationException("x"), stop: cts.Token).AsTask();
        task.IsCompleted.Should().BeFalse();
        await cts.CancelAsync();

        (await task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken))
            .Should().Be(SettlementAction.Requeue);
    }

    [Fact]
    public async Task SettleFailureAsync_WhenRedeliverCancelledByStop_ReturnsRequeue()
    {
        Harness h = new();
        h.AwaitCancellationOnRedeliver();
        using CancellationTokenSource cts = new();

        Task<SettlementAction> task = h.SettleAsync(Harness.Message(), new InvalidOperationException("x"), stop: cts.Token).AsTask();
        await cts.CancelAsync();

        (await task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken))
            .Should().Be(SettlementAction.Requeue);
        h.Sut.AmbiguousStreak.Should().Be(0, "a stop is not an ambiguous outcome");
    }

    [Fact]
    public async Task SettleFailureAsync_OperationCanceledWithStop_ReturnsRequeueWithoutPolicyOrTransport()
    {
        Harness h = new();
        using CancellationTokenSource cts = new();
        await cts.CancelAsync();

        SettlementAction action = await h.SettleAsync(
            Harness.Message(), new OperationCanceledException(cts.Token), stop: cts.Token);

        action.Should().Be(SettlementAction.Requeue);
        await h.Transport.DidNotReceiveWithAnyArgs().RedeliverAsync(default!, default, default, default);
        h.DeadLetterCalls.Should().Be(0);
    }

    [Fact]
    public async Task SettleFailureAsync_WhenTransportThrowsSynchronously_ReturnsRequeueAfterBackoff()
    {
        Harness h = new();
        h.ThrowOnRedeliver(new ObjectDisposedException("transport"));

        Task<SettlementAction> task = h.SettleAsync(Harness.Message(), new InvalidOperationException("x")).AsTask();
        await FakeTimePump.AdvanceUntilCompletedAsync(h.Time, task, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(10));

        (await task).Should().Be(SettlementAction.Requeue);
    }

    // ── Dead-letter decisions ─────────────────────────────────────────────────

    [Fact]
    public async Task SettleFailureAsync_WhenLevelsExhausted_ReturnsNackAndInvokesDeadLetter()
    {
        Harness h = new();

        SettlementAction action = await h.SettleAsync(Harness.Message(count: "2"), new InvalidOperationException("x"));

        action.Should().Be(SettlementAction.Nack);
        h.DeadLetterCalls.Should().Be(1);
        await h.Transport.DidNotReceiveWithAnyArgs().RedeliverAsync(default!, default, default, default);
    }

    [Fact]
    public async Task SettleFailureAsync_WhenPolicyIgnoresException_ReturnsNackWithoutRedeliver()
    {
        Harness h = new(configure: c => c.Ignore<ArgumentException>());

        SettlementAction action = await h.SettleAsync(Harness.Message(), new ArgumentException("x"));

        action.Should().Be(SettlementAction.Nack);
        h.DeadLetterCalls.Should().Be(1);
        await h.Transport.DidNotReceiveWithAnyArgs().RedeliverAsync(default!, default, default, default);
    }

    [Theory]
    [MemberData(nameof(DeserializationFailures))]
    public async Task SettleFailureAsync_DeserializationFailure_NeverCallsRedeliver(Exception ex)
    {
        Harness h = new();

        SettlementAction action = await h.SettleAsync(Harness.Message(), ex);

        action.Should().Be(SettlementAction.Nack);
        await h.Transport.DidNotReceiveWithAnyArgs().RedeliverAsync(default!, default, default, default);
    }

    [Fact]
    public async Task SettleFailureAsync_WhenPoison_ReturnsNackWithoutRedeliverOrDeadLetterCallback()
    {
        Harness h = new();

        SettlementAction action = await h.SettleAsync(Harness.Message(), new InvalidOperationException("x"), isPoison: true);

        action.Should().Be(SettlementAction.Nack);
        h.DeadLetterCalls.Should().Be(0);
        await h.Transport.DidNotReceiveWithAnyArgs().RedeliverAsync(default!, default, default, default);
    }

    [Fact]
    public async Task SettleFailureAsync_WhenDeadLetterCallbackThrows_StillReturnsNack()
    {
        Harness h = new(onDeadLetter: (_, _) => throw new InvalidOperationException("callback"));

        SettlementAction action = await h.SettleAsync(Harness.Message(count: "2"), new InvalidOperationException("x"));

        action.Should().Be(SettlementAction.Nack);
        h.Logger.Entries.Should().Contain(e => e.Level == LogLevel.Warning);
    }

    [Fact]
    public async Task SettleFailureAsync_WhenDeadLetterCallbackCancelledByStop_ReturnsRequeue()
    {
        using CancellationTokenSource cts = new();
        Harness h = new(onDeadLetter: (_, _) => throw new OperationCanceledException(cts.Token));
        await cts.CancelAsync();

        SettlementAction action = await h.SettleAsync(
            Harness.Message(count: "2"), new InvalidOperationException("x"), stop: cts.Token);

        action.Should().Be(SettlementAction.Requeue);
    }

    [Fact]
    public async Task SettleFailureAsync_WhenNoContext_DoesNotInvokeDeadLetterCallback()
    {
        Harness h = new();

        SettlementAction action = await h.SettleAsync(
            Harness.Message(count: "2"), new InvalidOperationException("x"), withContext: false);

        action.Should().Be(SettlementAction.Nack);
        h.DeadLetterCalls.Should().Be(0);
    }

    // ── Inbox claim deferral ──────────────────────────────────────────────────

    [Theory]
    [InlineData("0", 1)]
    [InlineData("2", 2)]
    public async Task SettleFailureAsync_InboxClaimActive_RedeliversToMaxOfCountAndOneWithoutPolicy(string count, int level)
    {
        Harness h = new(configure: c => c.Handle<ArgumentException>());

        SettlementAction action = await h.SettleAsync(
            Harness.Message(count: count), new InboxClaimActiveException("m", Endpoint));

        action.Should().Be(SettlementAction.Ack);
        await h.Transport.Received(1).RedeliverAsync(
            Arg.Any<InboundMessage>(), level, level == 1 ? LevelOneDelay : LevelTwoDelay, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task SettleFailureAsync_InboxClaimActive_WithTenDeferrals_ReturnsNackDeadLetter()
    {
        Harness h = new();

        SettlementAction action = await h.SettleAsync(
            Harness.Message(deferrals: "10"), new InboxClaimActiveException("m", Endpoint));

        action.Should().Be(SettlementAction.Nack);
        h.DeadLetterCalls.Should().Be(1);
        await h.Transport.DidNotReceiveWithAnyArgs().RedeliverAsync(default!, default, default, default);
    }

    [Fact]
    public async Task SettleFailureAsync_InboxClaimActive_DeferralsAboveLimitClamped_ReturnsNackDeadLetter()
    {
        Harness h = new();

        SettlementAction action = await h.SettleAsync(
            Harness.Message(deferrals: "999999999999"), new InboxClaimActiveException("m", Endpoint));

        action.Should().Be(SettlementAction.Nack);
        h.DeadLetterCalls.Should().Be(1);
    }

    [Fact]
    public async Task SettleFailureAsync_InboxClaimActive_WhenRejected_ReturnsReject()
    {
        Harness h = new();
        h.ThrowOnRedeliver(new DelayedRedeliveryRejectedException(Endpoint, 1, "nack"));

        SettlementAction action = await h.SettleAsync(Harness.Message(), new InboxClaimActiveException("m", Endpoint));

        action.Should().Be(SettlementAction.Reject);
    }

    [Fact]
    public async Task SettleFailureAsync_InboxClaimActive_WhenAmbiguous_BackoffThenRequeue()
    {
        Harness h = new();
        h.ThrowAmbiguous();

        Task<SettlementAction> task = h.SettleAsync(Harness.Message(), new InboxClaimActiveException("m", Endpoint)).AsTask();
        await FakeTimePump.AdvanceUntilCompletedAsync(h.Time, task, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(10));

        (await task).Should().Be(SettlementAction.Requeue);
    }

    [Fact]
    public async Task SettleFailureAsync_InboxClaimActive_WhenPoison_StillDefersNotParks()
    {
        Harness h = new();

        SettlementAction action = await h.SettleAsync(
            Harness.Message(), new InboxClaimActiveException("m", Endpoint), isPoison: true);

        action.Should().Be(SettlementAction.Ack);
        await h.Transport.Received(1).RedeliverAsync(
            Arg.Any<InboundMessage>(), 1, LevelOneDelay, Arg.Any<CancellationToken>());
    }

    // ── Logging ───────────────────────────────────────────────────────────────

    [Fact]
    public async Task SettleFailureAsync_Logs_CarryCorrelationIdParsedAsGuid()
    {
        Harness h = new();
        Guid correlation = Guid.NewGuid();

        await h.SettleAsync(
            Harness.Message(count: "2", correlationId: correlation.ToString()), new InvalidOperationException("x"));

        LogEntry supplementary = h.Logger.Entries.Single(e => e.State.ContainsKey("EndpointName"));
        supplementary.State["CorrelationId"].Should().Be(correlation);
        supplementary.State["EndpointName"].Should().Be(Endpoint);
    }

    [Theory]
    [InlineData("not-a-guid")]
    [InlineData("3f2504e0-4f89-11d3-9a0c-0305e82c3301\r\nforged")]
    public async Task SettleFailureAsync_Logs_NonGuidOrCrLfCorrelationIdLoggedAsNull(string value)
    {
        Harness h = new();

        await h.SettleAsync(Harness.Message(count: "2", correlationId: value), new InvalidOperationException("x"));

        h.Logger.Entries.Should().NotBeEmpty();
        h.Logger.Entries.Where(e => e.State.ContainsKey("CorrelationId"))
            .Should().OnlyContain(e => e.State["CorrelationId"] == null);
        h.Logger.Entries.Should().OnlyContain(e => !e.Text.Contains("forged") && !e.Text.Contains("not-a-guid"));
    }

    [Fact]
    public async Task SettleFailureAsync_Logs_MessageIdWithCrLfIsLoggedAsEmptyGuid()
    {
        Harness h = new();

        await h.SettleAsync(
            Harness.Message(count: "2", messageId: "abc\r\nforged entry"),
            new InvalidOperationException("x"),
            withContext: false);

        h.Logger.Entries.Should().NotBeEmpty();
        h.Logger.Entries.Where(e => e.State.ContainsKey("MessageId"))
            .Should().OnlyContain(e => (Guid)e.State["MessageId"]! == Guid.Empty);
        h.Logger.Entries.Should().OnlyContain(e => !e.Text.Contains("forged"));
    }

    [Fact]
    public async Task SettleFailureAsync_Logs_UseContextMessageIdWhenAvailable()
    {
        Harness h = new();
        Guid id = Guid.NewGuid();

        await h.SettleAsync(Harness.Message(count: "2"), new InvalidOperationException("x"), contextMessageId: id);

        h.Logger.Entries.Where(e => e.State.ContainsKey("MessageId"))
            .Should().OnlyContain(e => (Guid)e.State["MessageId"]! == id);
    }

    [Fact]
    public async Task SettleFailureAsync_DeadLetter_LogsRoutingToDeadLetterAndSupplementaryEntry()
    {
        Harness h = new();

        await h.SettleAsync(Harness.Message(count: "2"), new InvalidOperationException("x"));

        h.Logger.Entries.Should().Contain(e => e.Level == LogLevel.Error && e.Text.Contains("dead-letter"));
        h.Logger.Entries.Should().ContainSingle(e => e.State.ContainsKey("EndpointName"));
    }

    // ── Pure helpers ──────────────────────────────────────────────────────────

    [Theory]
    [InlineData(1, 2)]
    [InlineData(2, 4)]
    [InlineData(3, 8)]
    [InlineData(4, 16)]
    [InlineData(5, 30)]
    [InlineData(9, 30)]
    [InlineData(0, 2)]
    [InlineData(int.MaxValue, 30)]
    public void BackoffFor_ReturnsMinOfPowerOfTwoAndThirtySeconds(int k, int seconds) =>
        DelayedRedeliveryStage.BackoffFor(k).Should().Be(TimeSpan.FromSeconds(seconds));

    [Theory]
    [InlineData(false, 0, false)]
    [InlineData(false, 1, true)]
    [InlineData(true, 1, false)]
    public void UsesSingleAttempt_DependsOnFullRetryEachCycleAndLevel(bool full, int level, bool expected)
    {
        Harness h = new(configure: c =>
        {
            if (full)
            {
                c.FullRetryEachCycle();
            }
        });

        h.Sut.UsesSingleAttempt(level).Should().Be(expected);
    }

    [Theory]
    [InlineData(null, 0)]
    [InlineData("1", 1)]
    [InlineData("99", 2)]
    [InlineData("abc", 0)]
    public void ReadLevelCount_ClampsAndNeverThrows(string? value, int expected)
    {
        Harness h = new();
        Dictionary<string, string> headers = [];
        if (value is not null)
        {
            headers[DelayedRedeliveryHeaders.Count] = value;
        }

        h.Sut.ReadLevelCount(headers).Should().Be(expected);
    }

    [Fact]
    public void Policy_IsTheInstancePassedToTheConstructor()
    {
        Harness h = new();

        h.Sut.Policy.Should().BeSameAs(h.PolicyInstance);
    }

    // ── Harness ───────────────────────────────────────────────────────────────

    private sealed class Harness
    {
        private int _deadLetterCalls;

        internal Harness(
            Action<DelayedRedeliveryConfigurator>? configure = null,
            Func<MessageContext, Exception, Task>? onDeadLetter = null)
        {
            DelayedRedeliveryConfigurator configurator = new();
            configurator.Intervals(LevelOneDelay, LevelTwoDelay);
            configure?.Invoke(configurator);
            PolicyInstance = configurator.Build();

            Transport = Substitute.For<IDelayedRedeliveryTransport>();
            ConfigureTransport();
            Time = new FakeTimeProvider();
            Logger = new RecordingLogger();

            Sut = new DelayedRedeliveryStage(
                PolicyInstance,
                Transport,
                Endpoint,
                onDeadLetter is null
                    ? (_, _) =>
                    {
                        Interlocked.Increment(ref _deadLetterCalls);
                        return Task.CompletedTask;
                    }
                    : (ctx, ex) =>
                    {
                        Interlocked.Increment(ref _deadLetterCalls);
                        return onDeadLetter(ctx, ex);
                    },
                Logger,
                Time);
        }

        internal DelayedRedeliveryPolicy PolicyInstance { get; }

        internal IDelayedRedeliveryTransport Transport { get; }

        internal FakeTimeProvider Time { get; }

        internal RecordingLogger Logger { get; }

        internal DelayedRedeliveryStage Sut { get; }

        internal int DeadLetterCalls => Volatile.Read(ref _deadLetterCalls);

        // The substitute is configured once; behaviours swap through this field, because re-configuring a
        // substitute invokes its previously configured behaviour.
        private Func<CancellationToken, ValueTask> _behavior = static _ => default;

#pragma warning disable CA2012 // The substitute's configuration call is not an awaited ValueTask.
        private void ConfigureTransport() =>
            Transport.RedeliverAsync(default!, default, default, default).ReturnsForAnyArgs(
                ci => _behavior(ci.ArgAt<CancellationToken>(3)));
#pragma warning restore CA2012

        internal void Confirm() => _behavior = static _ => default;

        internal void ThrowOnRedeliver(Exception exception) => _behavior = _ => throw exception;

        internal void AwaitCancellationOnRedeliver() =>
            _behavior = ct => new ValueTask(Task.Delay(Timeout.Infinite, ct));

        internal void ThrowAmbiguous() => ThrowOnRedeliver(new TimeoutException("broker"));

        internal static InboundMessage Message(
            string? count = null,
            string? deferrals = null,
            string? correlationId = null,
            string messageId = "msg-1")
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

            return new InboundMessage(messageId, headers, ReadOnlySequence<byte>.Empty, 1);
        }

        internal ValueTask<SettlementAction> SettleAsync(
            InboundMessage message,
            Exception exception,
            bool isPoison = false,
            bool withContext = true,
            Guid? contextMessageId = null,
            CancellationToken stop = default)
        {
            MessageContext? context = withContext
                ? new MessageContext(
                    contextMessageId ?? Guid.NewGuid(),
                    message.Headers,
                    ReadOnlySequence<byte>.Empty,
                    Substitute.For<IServiceProvider>(),
                    Endpoint)
                : null;

            return Sut.SettleFailureAsync(message, context, exception, isPoison, stop);
        }
    }

    private sealed record LogEntry(LogLevel Level, string Text, Dictionary<string, object?> State);

    private sealed class RecordingLogger : ILogger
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

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            Dictionary<string, object?> values = [];
            if (state is IEnumerable<KeyValuePair<string, object?>> pairs)
            {
                foreach (KeyValuePair<string, object?> pair in pairs)
                {
                    values[pair.Key] = pair.Value;
                }
            }

            lock (_entries)
            {
                _entries.Add(new LogEntry(logLevel, formatter(state, exception), values));
            }
        }
    }
}
