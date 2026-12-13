using System.Buffers;
using System.Buffers.Binary;
using System.Diagnostics;
using System.Collections.Concurrent;
using System.Reflection;
using System.Threading.Channels;
using AwesomeAssertions;
using BareWire.Abstractions;
using BareWire.Abstractions.Exceptions;
using BareWire.Abstractions.Observability;
using BareWire.Abstractions.Serialization;
using BareWire.Abstractions.Transport;
using BareWire.Bus;
using BareWire.FlowControl;
using BareWire;
using BareWire.Pipeline;
using BareWire.Serialization;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace BareWire.UnitTests.Core.Bus;

public sealed class PublishBackpressureTests
{
    private static (BareWireBus Bus, ITransportAdapter Adapter) CreateBus(
        int maxPendingPublishes = 1_000,
        long maxPendingBytes = 256 * 1024 * 1024,
        BoundedChannelFullMode fullMode = BoundedChannelFullMode.Wait,
        ILogger<BareWireBus>? logger = null,
        IBareWireInstrumentation? instrumentation = null,
        int payloadBytes = 0,
        ITransportAdapter? transport = null)
    {
        ITransportAdapter adapter = Substitute.For<ITransportAdapter>();
        adapter.TransportName.Returns("test");
        adapter.SendBatchAsync(
                Arg.Any<IReadOnlyList<OutboundMessage>>(),
                Arg.Any<CancellationToken>())
               .Returns(callInfo =>
               {
                   var messages = callInfo.ArgAt<IReadOnlyList<OutboundMessage>>(0);
                   return Task.FromResult<IReadOnlyList<SendResult>>(
                       messages.Select(static _ => new SendResult(true, 0UL)).ToList());
               });

        IMessageSerializer serializer = Substitute.For<IMessageSerializer>();
        serializer.ContentType.Returns("application/json");
        serializer.When(s => s.Serialize(Arg.Any<BusTestMessage>(), Arg.Any<IBufferWriter<byte>>()))
                  .Do(ci =>
                  {
                      if (payloadBytes > 0)
                          ci.ArgAt<IBufferWriter<byte>>(1).Write(new byte[payloadBytes]);
                  });

        IDeserializerResolver deserializerResolver = Substitute.For<IDeserializerResolver>();

        MiddlewareChain chain = new([]);
        MessagePipeline pipeline = new(chain, deserializerResolver, NullLogger<MessagePipeline>.Instance, new NullInstrumentation());
        FlowController flowController = new(NullLogger<FlowController>.Instance);

        PublishFlowControlOptions options = new()
        {
            MaxPendingPublishes = maxPendingPublishes,
            MaxPendingBytes = maxPendingBytes,
            FullMode = fullMode,
        };

        BareWireBus bus = new(
            transport ?? adapter,
            new DefaultSerializerResolver(serializer),
            pipeline,
            flowController,
            options,
            logger ?? NullLogger<BareWireBus>.Instance,
            instrumentation ?? new NullInstrumentation());

        return (bus, adapter);
    }

    [Fact]
    public async Task PublishAsync_BelowLimit_CompletesImmediately()
    {
        // Arrange
        var (bus, _) = CreateBus(maxPendingBytes: 1024 * 1024);
        bus.StartPublishing();

        // Act + Assert
        Func<Task> act = () => bus.PublishAsync(new BusTestMessage("hello"));
        await act.Should().NotThrowAsync();

        await bus.DisposeAsync();
    }

    [Fact]
    public async Task PublishAsync_ByteLimitExceeded_ActivatesBackpressure()
    {
        // Arrange: Wait mode, publisher NOT started. The first message uses the whole limit, the second one blocks
        // and is cancelled.
        var (bus, _) = CreateBus(maxPendingBytes: 10, fullMode: BoundedChannelFullMode.Wait);

        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));
        byte[] payload = new byte[10];
        await bus.PublishRawAsync(payload, "application/octet-stream", CancellationToken.None);

        Func<Task> blockedCall = () => bus.PublishRawAsync(payload, "application/octet-stream", cts.Token);

        await blockedCall.Should().ThrowAsync<OperationCanceledException>();

        await bus.DisposeAsync();
    }

    [Fact]
    public async Task PublishAsync_DropWriteMode_DropsMessageWhenFull()
    {
        // Arrange: channel capacity 2, DropWrite mode. Publisher NOT started.
        var (bus, adapter) = CreateBus(
            maxPendingPublishes: 2,
            fullMode: BoundedChannelFullMode.DropWrite);

        await bus.PublishAsync(new BusTestMessage("1"));
        await bus.PublishAsync(new BusTestMessage("2"));

        // Third write: channel full, DropWrite silently discards.
        Func<Task> thirdWrite = () => bus.PublishAsync(new BusTestMessage("3"));
        await thirdWrite.Should().NotThrowAsync();

        // Adapter not called (publisher loop not started).
        await adapter.DidNotReceive().SendBatchAsync(
            Arg.Any<IReadOnlyList<OutboundMessage>>(),
            Arg.Any<CancellationToken>());

        await bus.DisposeAsync();
    }

    [Fact]
    public async Task PublishAsync_ChannelFull_WaitMode_BlocksUntilSpace()
    {
        // Arrange: capacity 1, Wait mode. Publisher started so it drains.
        var (bus, _) = CreateBus(maxPendingPublishes: 1, fullMode: BoundedChannelFullMode.Wait);
        bus.StartPublishing();

        // First publish fills the single slot.
        await bus.PublishAsync(new BusTestMessage("first"));

        // Second publish: channel may be full momentarily but publisher loop drains it.
        // If backpressure works, this will eventually complete (not hang) because the
        // publisher loop frees up space. Use a timeout to catch deadlocks.
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        Func<Task> secondPublish = () => bus.PublishAsync(new BusTestMessage("second"), cts.Token);

        await secondPublish.Should().NotThrowAsync("publisher loop should drain and unblock");

        await bus.DisposeAsync();
    }

    [Fact]
    public async Task PublishAsync_At90Percent_LogsHealthAlert()
    {
        // Arrange: capacity 10, DropWrite mode so we can fill without blocking.
        var logSink = new CapturingLogger();

        var (bus, _) = CreateBus(
            maxPendingPublishes: 10,
            fullMode: BoundedChannelFullMode.DropWrite,
            logger: logSink);

        // Health check runs BEFORE WriteAsync, so count observed is N-1 when publishing Nth.
        // Fill 10 of 10 slots — on the 10th publish, count is 9/10 = 90% → alert logged.
        for (int i = 0; i < 10; i++)
            await bus.PublishAsync(new BusTestMessage($"msg-{i}"));

        logSink.WarningLogged.Should().BeTrue("health alert should be logged when count reaches 90%");

        await bus.DisposeAsync();
    }

    public static MatrixTheoryData<string, bool> PathAndLimit =>
        new(["Publish", "PublishRaw", "SendRaw", "Send"], [false, true]);

    [Theory]
    [MemberData(nameof(PathAndLimit))]
    public async Task WritePath_AboveHealthThreshold_LogsTheAlertOncePerCrossing(string path, bool byteLimit)
    {
        // Every path writes 3 bytes, so both limits hold 10 messages.
        TaskCompletionSource gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        bool hold = false;
        CapturingLogger logger = new();
        var (bus, adapter) = CreateBus(
            maxPendingPublishes: byteLimit ? 1_000 : 10,
            maxPendingBytes: byteLimit ? 30 : 1_000,
            fullMode: BoundedChannelFullMode.Wait,
            logger: logger,
            payloadBytes: 3);
        adapter.SendBatchAsync(Arg.Any<IReadOnlyList<OutboundMessage>>(), Arg.Any<CancellationToken>())
            .Returns(async _ =>
            {
                if (Volatile.Read(ref hold))
                    await gate.Task;
                return (IReadOnlyList<SendResult>)[];
            });

        Task[] first = [.. Enumerable.Range(0, 12).Select(_ => WriteOnceAsync(bus, path))]; // loop not started
        int afterTheFirstCrossing = logger.Warnings;

        bus.StartPublishing();
        await Task.WhenAll(first).WaitAsync(s_limit, TestContext.Current.CancellationToken);
        await WaitUntilAsync(() => bus.PendingBytes == 0, s_limit);
        int afterTheBacklogWasSent = logger.Warnings;

        Volatile.Write(ref hold, true);
        Task[] second = [.. Enumerable.Range(0, 12).Select(_ => WriteOnceAsync(bus, path))];
        int afterTheSecondCrossing = logger.Warnings;
        gate.SetResult();
        await Task.WhenAll(second).WaitAsync(s_limit, TestContext.Current.CancellationToken);
        await bus.DisposeAsync();

        afterTheFirstCrossing.Should().Be(1);
        afterTheBacklogWasSent.Should().Be(1);
        afterTheSecondCrossing.Should().Be(2);
    }

    [Theory]
    [InlineData(85, 10, 1)]
    [InlineData(80, 15, 1)] // the alert is armed again below 80%, so a backlog hovering at 90% does not flood the log
    [InlineData(75, 20, 2)]
    public async Task PublishRawAsync_BacklogFallsAndCrossesTheThresholdAgain_LogsOnlyAfterAClearDrop(
        int steadyBytes, int extraBytes, int expectedAlerts)
    {
        CapturingLogger logger = new();
        var (bus, _) = CreateBus(maxPendingPublishes: 1, maxPendingBytes: 100,
            fullMode: BoundedChannelFullMode.Wait, logger: logger);
        await PublishBytesAsync(bus, steadyBytes); // loop never started: stays pending

        for (int crossing = 0; crossing < 2; crossing++)
        {
            using CancellationTokenSource cts = new();
            Task extra = bus.PublishRawAsync(new byte[extraBytes], "application/octet-stream", cts.Token);
            bus.PendingBytes.Should().Be(95);
            await cts.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => extra);
            bus.PendingBytes.Should().Be(steadyBytes);
        }

        // Only the byte alert counts here: the blocked writer also crosses the limit of one pending message.
        logger.ByteAlerts.Should().Be(expectedAlerts);
        await bus.DisposeAsync();
    }

    [Fact]
    public async Task PublishRawAsync_EverySentBatchFreesALargeShareOfAnExhaustedBudget_DoesNotLogPerBatch()
    {
        // The budget holds 64 messages, and one batch can send all of them: the admitted bytes swing between 0 and 100%
        // while most publishers keep waiting.
        CapturingLogger logger = new();
        int batches = 0;
        RecordingTransportAdapter transport = new()
        {
            OnSend = async _ =>
            {
                Interlocked.Increment(ref batches);
                await Task.Delay(1, CancellationToken.None);
            },
        };
        var (bus, _) = CreateBus(maxPendingPublishes: 100_000, maxPendingBytes: 256,
            fullMode: BoundedChannelFullMode.Wait, logger: logger, transport: transport);

        async Task PublishTenAsync()
        {
            for (int i = 0; i < 10; i++)
                await bus.PublishRawAsync(new byte[4], "application/octet-stream", CancellationToken.None);
        }

        Task[] publishers = [.. Enumerable.Range(0, 1_024).Select(_ => PublishTenAsync())];
        logger.ByteAlerts.Should().Be(1);
        bus.StartPublishing();
        await Task.WhenAll(publishers).WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
        await bus.DisposeAsync();

        // Not exactly one: the backlog really ends with the last publishers, and can rise once more before that.
        int sentBatches = Volatile.Read(ref batches);
        sentBatches.Should().BeGreaterThanOrEqualTo(160, "a batch holds at most 64 of the 10240 messages");
        logger.ByteAlerts.Should().BeLessThan(sentBatches / 20, "publishers were waiting for the budget all the time");
    }

    [Fact]
    public async Task PublishRawAsync_PublishersWaitForABudgetUsedBelowTheThreshold_LogsTheAlert()
    {
        CapturingLogger logger = new();
        var (bus, _) = CreateBus(
            maxPendingBytes: 100, fullMode: BoundedChannelFullMode.Wait, logger: logger);
        await PublishBytesAsync(bus, 40); // loop not started: stays pending
        await PublishBytesAsync(bus, 40);
        logger.ByteAlerts.Should().Be(0, "80% of the budget is used");

        Task[] waiting = [.. Enumerable.Range(0, 5).Select(_ => PublishBytesAsync(bus, 40))];

        bus.PendingBytes.Should().Be(80);
        logger.ByteAlerts.Should().Be(1, "five publishers wait because the budget is exhausted for them");
        await bus.DisposeAsync();
        await Assert.ThrowsAsync<ChannelClosedException>(() => Task.WhenAll(waiting).WaitAsync(s_limit));
    }

    [Fact]
    public async Task PublishRawAsync_WaitingPublishersAreCancelled_TheAlertIsArmedAgain()
    {
        CapturingLogger logger = new();
        var (bus, _) = CreateBus(
            maxPendingBytes: 100, fullMode: BoundedChannelFullMode.Wait, logger: logger);
        await PublishBytesAsync(bus, 70); // loop not started: stays pending

        for (int crossing = 1; crossing <= 2; crossing++)
        {
            using CancellationTokenSource cts = new();
            Task waiting = bus.PublishRawAsync(new byte[40], "application/octet-stream", cts.Token);
            logger.ByteAlerts.Should().Be(crossing, "110 bytes are pending or waiting");
            await cts.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting);
        }

        await bus.DisposeAsync();
    }

    [Theory]
    [InlineData(3)] // only the final, partial batch
    [InlineData(150)] // full batches as well
    public async Task DisposeAsync_TransportRejectsTheRemainingMessages_ReleasesTheirPendingAccounting(int messages)
    {
        PublishCounters counters = new();
        TaskCompletionSource firstSend = new(TaskCreationOptions.RunContinuationsAsynchronously);
        RecordingTransportAdapter transport = new()
        {
            OnSend = async cancellationToken =>
            {
                if (firstSend.TrySetResult())
                    await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                throw new InvalidOperationException("broker is gone");
            },
        };
        var (bus, _) = CreateBus(instrumentation: CreateRecordingInstrumentation(counters), transport: transport);
        bus.StartPublishing();
        await PublishBytesAsync(bus, 4);
        await firstSend.Task.WaitAsync(s_limit, TestContext.Current.CancellationToken);
        for (int i = 0; i < messages; i++)
            await PublishBytesAsync(bus, 4);

        await bus.DisposeAsync();

        bus.PendingBytes.Should().Be(0);
        Volatile.Read(ref counters.PendingSum).Should().Be(0);
    }

    private sealed class PublishCounters
    {
        public int PendingSum;
        public readonly ConcurrentDictionary<string, int> PendingByEndpoint = new();
        public int Published;
        public readonly ConcurrentQueue<(string Endpoint, string MessageType)> Rejected = new();
    }

    private static RecordingInstrumentation CreateRecordingInstrumentation(PublishCounters counters) => new(counters);

    // Hand-written because many writers call it at once: an NSubstitute proxy can throw when calls race.
    private sealed class RecordingInstrumentation(PublishCounters counters) : IBareWireInstrumentation
    {
        public void RecordPublishPending(string endpoint, int delta)
        {
            counters.PendingByEndpoint.AddOrUpdate(endpoint, delta, (_, sum) => sum + delta);
            Interlocked.Add(ref counters.PendingSum, delta);
        }

        public void RecordPublish(string endpoint, string messageType, int messageSize) =>
            Interlocked.Increment(ref counters.Published);

        public void RecordPublishRejected(string endpoint, string messageType) =>
            counters.Rejected.Enqueue((endpoint, messageType));

        public Activity? StartPublishActivity(string messageType, string destination, Guid messageId) => null;

        public Activity? StartConsumeActivity(
            string messageType, string endpoint, Guid messageId, IReadOnlyDictionary<string, string> headers) => null;

        public Activity? StartSagaTransitionActivity(
            string sagaType, string stateFrom, string stateTo, Guid correlationId) => null;

        public Activity? ExtractTraceContext(
            IReadOnlyDictionary<string, string> headers, string operationName) => null;

        public void InjectTraceContext(Activity? activity, IDictionary<string, string> headers) { }

        public void RecordConsume(string endpoint, string messageType, double durationMs, int messageSize) { }

        public void RecordFailure(string endpoint, string messageType, string errorType) { }

        public void RecordRetryAttempt(string endpoint, string messageType, string errorType) { }

        public void RecordDeadLetter(string endpoint, string messageType) { }

        public void RecordInflight(string endpoint, string messageType, int delta, int bytesDelta) { }
    }

    // Messages the adapter received across all SendBatchAsync calls.
    private static int SentCount(ITransportAdapter adapter) =>
        adapter.ReceivedCalls()
            .Where(c => c.GetMethodInfo().Name == nameof(ITransportAdapter.SendBatchAsync))
            .Sum(c => ((IReadOnlyList<OutboundMessage>)c.GetArguments()[0]!).Count);

    // Polls until the condition holds or the deadline passes; the asserts that follow report the actual values.
    private static async Task WaitUntilAsync(Func<bool> condition, TimeSpan timeout)
    {
        using CancellationTokenSource deadline = new(timeout);
        while (!condition() && !deadline.IsCancellationRequested)
            await Task.Delay(10, CancellationToken.None);
    }

    private static readonly byte[] RawPayload = [1, 2, 3];
    private static readonly Uri OrdersAddress = new("rabbitmq://localhost/orders");

    // One write through the named path. Typed paths serialize 3 bytes (CreateBus payloadBytes: 3),
    // raw paths send RawPayload, so every path counts 3 bytes against the budget.
    private static async Task WriteOnceAsync(BareWireBus bus, string path, CancellationToken cancellationToken = default)
    {
        ISendEndpoint endpoint = await bus.GetSendEndpoint(OrdersAddress, cancellationToken);
        Task write = path switch
        {
            "Publish" => bus.PublishAsync(new BusTestMessage("m"), cancellationToken),
            "PublishRaw" => bus.PublishRawAsync(RawPayload, "application/octet-stream", cancellationToken),
            "SendRaw" => endpoint.SendRawAsync(RawPayload, "application/octet-stream", cancellationToken),
            "Send" => endpoint.SendAsync(new BusTestMessage("m"), cancellationToken),
            _ => throw new ArgumentOutOfRangeException(nameof(path), path, null),
        };
        await write;
    }

    [Theory]
    [InlineData(BoundedChannelFullMode.DropWrite, 2)]
    [InlineData(BoundedChannelFullMode.DropNewest, 3)]
    [InlineData(BoundedChannelFullMode.DropOldest, 3)]
    public async Task PublishAsync_DropModeChannelFull_PendingNetsToZeroAndRecordsRejected(
        BoundedChannelFullMode fullMode, int expectedPublished)
    {
        PublishCounters counters = new();
        var (bus, adapter) = CreateBus(maxPendingPublishes: 2, fullMode: fullMode,
            instrumentation: CreateRecordingInstrumentation(counters), payloadBytes: 3);

        // Publisher loop not started: the third write meets a full channel.
        for (int i = 0; i < 3; i++)
            await bus.PublishAsync(new BusTestMessage($"msg-{i}"));

        bus.StartPublishing();
        await WaitUntilAsync(
            () => SentCount(adapter) == 2 && Volatile.Read(ref counters.PendingSum) == 0 && bus.PendingBytes == 0,
            TimeSpan.FromSeconds(5));

        SentCount(adapter).Should().Be(2);
        Volatile.Read(ref counters.PendingSum).Should().Be(0);
        bus.PendingBytes.Should().Be(0);
        counters.Rejected.Should().ContainSingle().Which.MessageType.Should().Be(nameof(BusTestMessage));
        // DropNewest/DropOldest evict a message that was already accepted and counted as published.
        Volatile.Read(ref counters.Published).Should().Be(expectedPublished);

        await bus.DisposeAsync();
    }

    [Theory]
    [InlineData("PublishRaw", "", "raw")]
    [InlineData("SendRaw", "orders", "raw")]
    [InlineData("Send", "orders", nameof(BusTestMessage))]
    public async Task WritePath_DropWriteChannelFull_RecordsRejectedInsteadOfPublish(
        string path, string expectedEndpoint, string expectedMessageType)
    {
        PublishCounters counters = new();
        var (bus, adapter) = CreateBus(maxPendingPublishes: 1, fullMode: BoundedChannelFullMode.DropWrite,
            instrumentation: CreateRecordingInstrumentation(counters), payloadBytes: 3);

        await WriteOnceAsync(bus, path);
        await WriteOnceAsync(bus, path); // channel full: DropWrite discards it

        bus.StartPublishing();
        await WaitUntilAsync(
            () => SentCount(adapter) == 1 && Volatile.Read(ref counters.PendingSum) == 0 && bus.PendingBytes == 0,
            TimeSpan.FromSeconds(5));

        SentCount(adapter).Should().Be(1);
        Volatile.Read(ref counters.PendingSum).Should().Be(0);
        bus.PendingBytes.Should().Be(0);
        Volatile.Read(ref counters.Published).Should().Be(1);
        counters.Rejected.Should().ContainSingle().Which.Should().Be((expectedEndpoint, expectedMessageType));

        await bus.DisposeAsync();
    }

    // One response through the typed or the raw response path; both count 3 bytes (payloadBytes: 3 / RawPayload).
    private static Task RespondOnceAsync(
        IResponseSendEndpoint replyEndpoint, bool raw, CancellationToken cancellationToken = default) =>
        raw
            ? replyEndpoint.SendRawResponseAsync(
                RawPayload, "application/octet-stream", headerContributor: null, cancellationToken)
            : replyEndpoint.SendResponseAsync(new BusTestMessage("response"), cancellationToken);

    [Theory]
    [InlineData(BoundedChannelFullMode.DropWrite, false, nameof(BusTestMessage))]
    [InlineData(BoundedChannelFullMode.DropNewest, false, "unknown")]
    [InlineData(BoundedChannelFullMode.DropOldest, false, "unknown")]
    [InlineData(BoundedChannelFullMode.DropWrite, true, "raw")]
    [InlineData(BoundedChannelFullMode.DropNewest, true, "unknown")]
    [InlineData(BoundedChannelFullMode.DropOldest, true, "unknown")]
    public async Task ResponsePath_DropModeChannelFull_TagsRejectedAsReply(
        BoundedChannelFullMode fullMode, bool raw, string expectedMessageType)
    {
        PublishCounters counters = new();
        var (bus, adapter) = CreateBus(maxPendingPublishes: 1, fullMode: fullMode,
            instrumentation: CreateRecordingInstrumentation(counters), payloadBytes: 3);
        var replyEndpoint = (IResponseSendEndpoint)await bus.GetSendEndpoint(
            new Uri("rabbitmq://localhost/bw.reply.client-1"));

        // Capacity 1, loop not started. DropWrite discards the incoming item, so the response is written
        // second; DropNewest and DropOldest evict the buffered item, so the response is written first.
        if (fullMode == BoundedChannelFullMode.DropWrite)
        {
            await bus.PublishAsync(new BusTestMessage("filler"));
            await RespondOnceAsync(replyEndpoint, raw);
        }
        else
        {
            await RespondOnceAsync(replyEndpoint, raw);
            await bus.PublishAsync(new BusTestMessage("filler"));
        }

        bus.StartPublishing();
        await WaitUntilAsync(
            () => SentCount(adapter) == 1 && Volatile.Read(ref counters.PendingSum) == 0 && bus.PendingBytes == 0,
            TimeSpan.FromSeconds(5));

        SentCount(adapter).Should().Be(1);
        Volatile.Read(ref counters.PendingSum).Should().Be(0);
        bus.PendingBytes.Should().Be(0);
        // A fixed tag, never the reply queue name the request sender chose.
        counters.Rejected.Should().ContainSingle().Which.Should().Be(("(reply)", expectedMessageType));
        counters.PendingByEndpoint.Should().BeEquivalentTo(
            new Dictionary<string, int> { ["(reply)"] = 0, [typeof(BusTestMessage).FullName!] = 0 });

        await bus.DisposeAsync();
    }

    [Theory]
    [InlineData("Sent", false)]
    [InlineData("Sent", true)]
    [InlineData("TokenAlreadyCancelled", false)]
    [InlineData("TokenAlreadyCancelled", true)]
    [InlineData("CancelledWhileBlocked", false)]
    [InlineData("CancelledWhileBlocked", true)]
    [InlineData("BusClosedWhileBlocked", false)]
    [InlineData("BusClosedWhileBlocked", true)]
    public async Task ResponsePath_EveryOutcome_CountsPendingUnderTheReplyTag(string outcome, bool raw)
    {
        PublishCounters counters = new();
        var (bus, _) = CreateBus(maxPendingPublishes: 1, fullMode: BoundedChannelFullMode.Wait,
            instrumentation: CreateRecordingInstrumentation(counters), payloadBytes: 3);
        // The sender of the request chooses the reply queue name, so it must not reach a metric tag.
        var replyEndpoint = (IResponseSendEndpoint)await bus.GetSendEndpoint(
            new Uri("queue://localhost/chosen-by-the-sender?correlation-id=1"));

        using CancellationTokenSource cts = new();
        switch (outcome)
        {
            case "Sent":
                await RespondOnceAsync(replyEndpoint, raw, cts.Token);
                break;

            case "TokenAlreadyCancelled":
                await cts.CancelAsync();
                Func<Task> refused = () => RespondOnceAsync(replyEndpoint, raw, cts.Token);
                await refused.Should().ThrowAsync<OperationCanceledException>();
                break;

            case "CancelledWhileBlocked":
                await RespondOnceAsync(replyEndpoint, raw, cts.Token); // loop not started: the channel is full
                Task cancelled = RespondOnceAsync(replyEndpoint, raw, cts.Token);
                await cts.CancelAsync();
                await ((Func<Task>)(() => cancelled)).Should().ThrowAsync<OperationCanceledException>();
                break;

            case "BusClosedWhileBlocked":
                await RespondOnceAsync(replyEndpoint, raw, cts.Token); // loop not started: the channel is full
                Task late = RespondOnceAsync(replyEndpoint, raw, cts.Token);
                await bus.DisposeAsync();
                await ((Func<Task>)(() => late)).Should().ThrowAsync<ChannelClosedException>();
                break;

            default:
                throw new ArgumentOutOfRangeException(nameof(outcome), outcome, null);
        }

        // A closed bus whose loop never ran keeps the first response in the channel; only the blocked one is undone.
        int expectedPending = outcome == "BusClosedWhileBlocked" ? 1 : 0;
        if (expectedPending == 0)
            bus.StartPublishing();

        await WaitUntilAsync(
            () => Volatile.Read(ref counters.PendingSum) == expectedPending, TimeSpan.FromSeconds(5));

        counters.PendingByEndpoint.Should().BeEquivalentTo(
            new Dictionary<string, int> { ["(reply)"] = expectedPending });

        await bus.DisposeAsync();
    }

    [Theory]
    [InlineData("Publish")]
    [InlineData("PublishRaw")]
    [InlineData("SendRaw")]
    [InlineData("Send")]
    public async Task WritePath_WriteCancelledWhileChannelFull_PendingNetsToZero(string path)
    {
        PublishCounters counters = new();
        var (bus, adapter) = CreateBus(maxPendingPublishes: 1, fullMode: BoundedChannelFullMode.Wait,
            instrumentation: CreateRecordingInstrumentation(counters), payloadBytes: 3);

        await WriteOnceAsync(bus, path); // loop not started: channel now full

        using CancellationTokenSource cts = new(TimeSpan.FromMilliseconds(100));
        Func<Task> blocked = () => WriteOnceAsync(bus, path, cts.Token);
        await blocked.Should().ThrowAsync<OperationCanceledException>();

        bus.StartPublishing();
        await WaitUntilAsync(
            () => SentCount(adapter) == 1 && Volatile.Read(ref counters.PendingSum) == 0 && bus.PendingBytes == 0,
            TimeSpan.FromSeconds(5));

        SentCount(adapter).Should().Be(1);
        Volatile.Read(ref counters.PendingSum).Should().Be(0);
        bus.PendingBytes.Should().Be(0);
        Volatile.Read(ref counters.Published).Should().Be(1);
        counters.Rejected.Should().BeEmpty();

        await bus.DisposeAsync();
    }

    [Fact]
    public async Task PublishAsync_BlockedWriteWhenBusDisposed_RollsBackPending()
    {
        PublishCounters counters = new();
        var (bus, _) = CreateBus(maxPendingPublishes: 1, fullMode: BoundedChannelFullMode.Wait,
            instrumentation: CreateRecordingInstrumentation(counters), payloadBytes: 3);

        await bus.PublishAsync(new BusTestMessage("fills-the-slot")); // loop never started: channel now full
        Task blocked = bus.PublishAsync(new BusTestMessage("blocked"));
        blocked.IsCompleted.Should().BeFalse("the write waits for space in the full channel");

        await bus.DisposeAsync(); // completes the channel: the waiting write fails with ChannelClosedException
        Func<Task> act = () => blocked;
        await act.Should().ThrowAsync<ChannelClosedException>();

        // Only the message that entered the channel is still counted.
        Volatile.Read(ref counters.PendingSum).Should().Be(1);
        bus.PendingBytes.Should().Be(3);
        Volatile.Read(ref counters.Published).Should().Be(1);
        counters.Rejected.Should().BeEmpty();
    }

    [Fact]
    public async Task PublishAsync_TokenAlreadyCancelled_ThrowsAndLeavesNothingPending()
    {
        PublishCounters counters = new();
        var (bus, _) = CreateBus(fullMode: BoundedChannelFullMode.Wait,
            instrumentation: CreateRecordingInstrumentation(counters), payloadBytes: 3);
        using CancellationTokenSource cts = new();
        await cts.CancelAsync();

        // The channel has room: only the token refuses the write, as WriteAsync did before the fix.
        Func<Task> act = () => bus.PublishAsync(new BusTestMessage("m"), cts.Token);
        await act.Should().ThrowAsync<OperationCanceledException>();

        Volatile.Read(ref counters.PendingSum).Should().Be(0);
        bus.PendingBytes.Should().Be(0);
        Volatile.Read(ref counters.Published).Should().Be(0);
        counters.Rejected.Should().BeEmpty();

        await bus.DisposeAsync();
    }

    [Fact]
    public async Task PublishRawAsync_ManyConcurrentWritersInWaitMode_AllMessagesSentOnceAndPendingNetsToZero()
    {
        const int writers = 64;
        const int perWriter = 25;
        const int total = writers * perWriter;

        PublishCounters counters = new();
        var (bus, adapter) = CreateBus(maxPendingPublishes: 4, fullMode: BoundedChannelFullMode.Wait,
            instrumentation: CreateRecordingInstrumentation(counters));

        // A slow transport keeps the small channel full, so most writers wait for space.
        adapter.SendBatchAsync(Arg.Any<IReadOnlyList<OutboundMessage>>(), Arg.Any<CancellationToken>())
            .Returns(async _ =>
            {
                await Task.Delay(2, CancellationToken.None);
                return (IReadOnlyList<SendResult>)[];
            });
        bus.StartPublishing();

        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(60));
        Task[] tasks = Enumerable.Range(0, writers)
            .Select(_ => Task.Run(async () =>
            {
                for (int i = 0; i < perWriter; i++)
                    await bus.PublishRawAsync(RawPayload, "application/octet-stream", deadline.Token);
            }, CancellationToken.None))
            .ToArray();
        await Task.WhenAll(tasks);

        await WaitUntilAsync(
            () => SentCount(adapter) >= total && Volatile.Read(ref counters.PendingSum) == 0 && bus.PendingBytes == 0,
            TimeSpan.FromSeconds(30));

        SentCount(adapter).Should().Be(total);
        Volatile.Read(ref counters.PendingSum).Should().Be(0);
        bus.PendingBytes.Should().Be(0);
        Volatile.Read(ref counters.Published).Should().Be(total);
        counters.Rejected.Should().BeEmpty();

        await bus.DisposeAsync();
    }

    // ── Writers blocked on a full channel ────────────────────────────────────

    private static int[] BatchSizes(ITransportAdapter adapter) =>
        [.. adapter.ReceivedCalls()
            .Where(c => c.GetMethodInfo().Name == nameof(ITransportAdapter.SendBatchAsync))
            .Select(c => ((IReadOnlyList<OutboundMessage>)c.GetArguments()[0]!).Count)];

    private static void RecordSentIds(ITransportAdapter adapter, ConcurrentQueue<int> sent, int delayMs = 0)
    {
        adapter.SendBatchAsync(Arg.Any<IReadOnlyList<OutboundMessage>>(), Arg.Any<CancellationToken>())
            .Returns(async ci =>
            {
                foreach (OutboundMessage m in ci.ArgAt<IReadOnlyList<OutboundMessage>>(0))
                {
                    if (m.Body.Length == sizeof(int))
                        sent.Enqueue(BinaryPrimitives.ReadInt32LittleEndian(m.Body.Span));
                }

                if (delayMs > 0)
                    await Task.Delay(delayMs, CancellationToken.None);
                else
                    await Task.Yield();
                return (IReadOnlyList<SendResult>)[];
            });
    }

    [Theory]
    [InlineData("Publish", false)]
    [InlineData("Publish", true)]
    [InlineData("PublishRaw", false)]
    [InlineData("PublishRaw", true)]
    [InlineData("SendRaw", false)]
    [InlineData("SendRaw", true)]
    [InlineData("Send", false)]
    [InlineData("Send", true)]
    public async Task WritePath_WritersBlockedOnFullChannel_JoinTheFirstBatch(string path, bool cancellableToken)
    {
        const int capacity = 4;
        const int writes = 32;
        PublishCounters counters = new();
        var (bus, adapter) = CreateBus(maxPendingPublishes: capacity, fullMode: BoundedChannelFullMode.Wait,
            instrumentation: CreateRecordingInstrumentation(counters), payloadBytes: 3);
        using CancellationTokenSource cts = new();
        CancellationToken token = cancellableToken ? cts.Token : CancellationToken.None;

        // Loop not started: the first writes fill the channel, the rest block in arrival order.
        Task[] inFlight = [.. Enumerable.Range(0, writes).Select(_ => WriteOnceAsync(bus, path, token))];
        inFlight.Count(static t => !t.IsCompleted).Should().Be(writes - capacity);

        bus.StartPublishing();
        await Task.WhenAll(inFlight);
        await WaitUntilAsync(
            () => SentCount(adapter) == writes && Volatile.Read(ref counters.PendingSum) == 0 && bus.PendingBytes == 0,
            TimeSpan.FromSeconds(5));

        BatchSizes(adapter)[0].Should().Be(writes,
            "the publisher loop takes the blocked writers' messages into the batch it is building");
        Volatile.Read(ref counters.Published).Should().Be(writes);
        counters.Rejected.Should().BeEmpty();
        await bus.DisposeAsync();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PublishRawAsync_MoreBlockedWritersThanABatch_FirstBatchHasSixtyFourAndOrderIsFifo(
        bool cancellableToken)
    {
        const int writes = 150;
        var (bus, adapter) = CreateBus(maxPendingPublishes: 4, fullMode: BoundedChannelFullMode.Wait);
        ConcurrentQueue<int> sent = [];
        RecordSentIds(adapter, sent);
        using CancellationTokenSource cts = new();
        CancellationToken token = cancellableToken ? cts.Token : CancellationToken.None;

        Task[] inFlight = [.. Enumerable.Range(0, writes)
            .Select(i => bus.PublishRawAsync(BitConverter.GetBytes(i), "application/octet-stream", token))];

        bus.StartPublishing();
        await Task.WhenAll(inFlight);
        await WaitUntilAsync(() => sent.Count == writes && bus.PendingBytes == 0, TimeSpan.FromSeconds(5));

        sent.Should().Equal(Enumerable.Range(0, writes), "blocked writers are admitted in arrival order");
        BatchSizes(adapter)[0].Should().Be(64);
        BatchSizes(adapter).Sum().Should().Be(writes);
        await bus.DisposeAsync();
    }

    // ── Byte budget ──────────────────────────────────────────────────────────

    private static readonly TimeSpan s_limit = TimeSpan.FromSeconds(5);

    private static Task PublishBytesAsync(BareWireBus bus, int count) =>
        bus.PublishRawAsync(new byte[count], "application/octet-stream", CancellationToken.None);

    [Theory]
    [InlineData("Publish")]
    [InlineData("PublishRaw")]
    [InlineData("SendRaw")]
    [InlineData("Send")]
    public async Task WritePath_MessageLargerThanMaxPendingBytes_IsSent(string path)
    {
        var (bus, adapter) = CreateBus(maxPendingBytes: 2, fullMode: BoundedChannelFullMode.Wait, payloadBytes: 3);
        bus.StartPublishing();

        for (int i = 0; i < 3; i++)
            await WriteOnceAsync(bus, path).WaitAsync(s_limit, TestContext.Current.CancellationToken);

        await bus.DisposeAsync();
        SentCount(adapter).Should().Be(3);
        bus.PendingBytes.Should().Be(0);
    }

    [Fact]
    public async Task PublishRawAsync_MessageLargerThanMaxPendingBytes_WaitsUntilNothingElseIsPending()
    {
        var (bus, adapter) = CreateBus(maxPendingBytes: 10, fullMode: BoundedChannelFullMode.Wait);
        await PublishBytesAsync(bus, 1); // loop not started: stays pending
        Task oversized = PublishBytesAsync(bus, 11);
        oversized.IsCompleted.Should().BeFalse("another message is still pending");

        bus.StartPublishing();
        await oversized.WaitAsync(s_limit, TestContext.Current.CancellationToken);

        await bus.DisposeAsync();
        BatchSizes(adapter).Should().Equal(1, 1);
    }

    [Fact]
    public async Task PublishRawAsync_WaitingBehindAMessageLargerThanMaxPendingBytes_IsSent()
    {
        var (bus, adapter) = CreateBus(maxPendingBytes: 10, fullMode: BoundedChannelFullMode.Wait);
        await PublishBytesAsync(bus, 10); // loop not started: uses the whole budget
        Task[] waiting = [PublishBytesAsync(bus, 11), PublishBytesAsync(bus, 1)];
        waiting.Should().OnlyContain(static t => !t.IsCompleted);

        bus.StartPublishing();
        await Task.WhenAll(waiting).WaitAsync(s_limit, TestContext.Current.CancellationToken);

        await bus.DisposeAsync();
        SentCount(adapter).Should().Be(3);
    }

    [Fact]
    public async Task PublishRawAsync_BudgetFreedForAllWaiters_AdmitsThemAllAfterOneBatch()
    {
        TaskCompletionSource secondBatch = new(TaskCreationOptions.RunContinuationsAsynchronously);
        int batches = 0;
        RecordingTransportAdapter transport = new()
        {
            OnSend = _ => Interlocked.Increment(ref batches) == 1 ? Task.CompletedTask : secondBatch.Task,
        };
        var (bus, _) = CreateBus(maxPendingBytes: 20, fullMode: BoundedChannelFullMode.Wait, transport: transport);
        await PublishBytesAsync(bus, 20); // loop not started: uses the whole budget
        Task[] waiting = [.. Enumerable.Range(0, 5).Select(_ => PublishBytesAsync(bus, 4))];
        waiting.Should().OnlyContain(static t => !t.IsCompleted, "the byte budget is exhausted");

        bus.StartPublishing();
        Task admitted = Task.WhenAll(waiting);
        await Task.WhenAny(admitted, Task.Delay(s_limit, TestContext.Current.CancellationToken));
        int admittedAfterOneBatch = waiting.Count(static t => t.IsCompletedSuccessfully);

        secondBatch.SetResult();
        await admitted.WaitAsync(s_limit, TestContext.Current.CancellationToken);
        await bus.DisposeAsync();
        admittedAfterOneBatch.Should().Be(5, "the first batch freed enough bytes for all of them");
        bus.PendingBytes.Should().Be(0);
    }

    // One publisher waits for the budget and did not fit when bytes were freed. Loop not started, channel capacity 1:
    // 6 bytes are in the channel, 4 bytes are freed by cancelling a publisher blocked on the full channel.
    private static async Task<Task> ClaimByteBudgetAsync(BareWireBus bus, int size, CancellationToken cancellationToken)
    {
        await PublishBytesAsync(bus, 6);
        using CancellationTokenSource blocked = new();
        Task refused = bus.PublishRawAsync(new byte[4], "application/octet-stream", blocked.Token);
        Task claimant = bus.PublishRawAsync(new byte[size], "application/octet-stream", cancellationToken);
        bus.PendingBytes.Should().Be(10, "the budget is used up");
        await blocked.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => refused);
        return claimant;
    }

    [Theory]
    [InlineData(8)] // fits the budget on its own
    [InlineData(11)] // larger than the whole budget
    public async Task PublishRawAsync_WokenPublisherDoesNotFit_SmallerOnesWaitUntilItHasPassed(int size)
    {
        ConcurrentQueue<int> sentSizes = new();
        var (bus, adapter) = CreateBus(
            maxPendingPublishes: 1, maxPendingBytes: 10, fullMode: BoundedChannelFullMode.Wait);
        adapter.SendBatchAsync(Arg.Any<IReadOnlyList<OutboundMessage>>(), Arg.Any<CancellationToken>())
            .Returns(ci =>
            {
                foreach (OutboundMessage m in ci.ArgAt<IReadOnlyList<OutboundMessage>>(0))
                    sentSizes.Enqueue(m.Body.Length);
                return Task.FromResult<IReadOnlyList<SendResult>>([]);
            });
        Task large = await ClaimByteBudgetAsync(bus, size, CancellationToken.None);
        await WaitUntilAsync(() => bus.ByteBudgetClaimed, s_limit);

        Task[] small = [.. Enumerable.Range(0, 4).Select(_ => PublishBytesAsync(bus, 1))];
        bus.PendingBytes.Should().Be(6, "the small messages fit, but a steady flow of them would starve the large one");

        bus.StartPublishing();
        await Task.WhenAll([large, .. small]).WaitAsync(s_limit, TestContext.Current.CancellationToken);
        await bus.DisposeAsync();
        // The claim orders the admission only: an admitted publisher still has to write to the channel.
        sentSizes.Should().BeEquivalentTo([6, size, 1, 1, 1, 1]);
        bus.PendingBytes.Should().Be(0);
        bus.ByteBudgetClaimed.Should().BeFalse();
    }

    [Fact]
    public async Task PublishRawAsync_PublisherWithTheClaimIsCancelled_TheOthersAreAdmittedWithoutAnotherBatch()
    {
        var (bus, _) = CreateBus(maxPendingPublishes: 1, maxPendingBytes: 10, fullMode: BoundedChannelFullMode.Wait);
        using CancellationTokenSource cts = new();
        Task claimant = await ClaimByteBudgetAsync(bus, 8, cts.Token);
        await WaitUntilAsync(() => bus.ByteBudgetClaimed, s_limit);
        Task[] small = [.. Enumerable.Range(0, 4).Select(_ => PublishBytesAsync(bus, 1))];
        bus.PendingBytes.Should().Be(6);

        await cts.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => claimant);
        await WaitUntilAsync(() => bus.PendingBytes == 10, s_limit); // loop never started: no batch frees any bytes
        bus.PendingBytes.Should().Be(10);
        bus.ByteBudgetClaimed.Should().BeFalse();
        await bus.DisposeAsync();
        await Assert.ThrowsAsync<ChannelClosedException>(() => Task.WhenAll(small).WaitAsync(s_limit));
        bus.PendingBytes.Should().Be(6, "only the message that entered the channel is still counted");
    }

    [Fact]
    public async Task DisposeAsync_WhileTheByteBudgetIsClaimed_ReleasesEveryWaitingPublisher()
    {
        var (bus, _) = CreateBus(maxPendingPublishes: 1, maxPendingBytes: 10, fullMode: BoundedChannelFullMode.Wait);
        List<Task> waiting = [await ClaimByteBudgetAsync(bus, 8, CancellationToken.None)];
        await WaitUntilAsync(() => bus.ByteBudgetClaimed, s_limit);
        waiting.AddRange(Enumerable.Range(0, 20).Select(_ => PublishBytesAsync(bus, 1)));

        await bus.DisposeAsync();

        await Task.WhenAny(Task.WhenAll(waiting), Task.Delay(s_limit, TestContext.Current.CancellationToken));
        waiting.Select(static t => t.Exception?.InnerException).Should().AllBeOfType<ChannelClosedException>();
        bus.PendingBytes.Should().Be(6);
        bus.ByteBudgetClaimed.Should().BeFalse();
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public async Task PublishRawAsync_MixedSizesWithCancellationsOnATightBudget_NobodyIsLeftWaiting(int seed)
    {
        RecordingTransportAdapter transport = new() { OnSend = static async _ => await Task.Yield() };
        PublishCounters counters = new();
        var (bus, _) = CreateBus(maxPendingPublishes: 4, maxPendingBytes: 20, fullMode: BoundedChannelFullMode.Wait,
            instrumentation: CreateRecordingInstrumentation(counters), transport: transport);
        bus.StartPublishing();

        Task[] publishers = [.. Enumerable.Range(0, 32).Select(p => Task.Run(async () =>
        {
            Random random = new((seed * 1_000) + p);
            for (int i = 0; i < 300; i++)
            {
                using CancellationTokenSource cts = new();
                Task publish = bus.PublishRawAsync(
                    new byte[random.Next(4, 26)], "application/octet-stream", cts.Token);
                if (random.Next(4) == 0)
                    await cts.CancelAsync();
                try
                {
                    await publish;
                }
                catch (OperationCanceledException)
                {
                }
            }
        }, TestContext.Current.CancellationToken))];

        await Task.WhenAll(publishers).WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
        await WaitUntilAsync(() => bus.IsPublishIdle && bus.PendingBytes == 0, s_limit);
        bus.IsPublishIdle.Should().BeTrue();
        bus.PendingBytes.Should().Be(0);
        Volatile.Read(ref counters.PendingSum).Should().Be(0);
        bus.ByteBudgetClaimed.Should().BeFalse();
        await bus.DisposeAsync();
    }

    [Theory]
    [InlineData(0, 1, "MaxPendingPublishes")]
    [InlineData(-1, 1, "MaxPendingPublishes")]
    [InlineData(1, 0, "MaxPendingBytes")]
    [InlineData(1, -1, "MaxPendingBytes")]
    public void Constructor_LimitNotPositive_ThrowsConfigurationException(
        int maxPendingPublishes, long maxPendingBytes, string option)
    {
        Action act = () => CreateBus(maxPendingPublishes, maxPendingBytes);

        act.Should().Throw<BareWireConfigurationException>()
            .Which.OptionName.Should().Be($"PublishFlowControlOptions.{option}");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PublishRawAsync_WaitingForTheByteBudgetWhenBusDisposed_FailsWithChannelClosed(
        bool cancellableToken)
    {
        PublishCounters counters = new();
        var (bus, _) = CreateBus(maxPendingPublishes: 10, maxPendingBytes: 3, fullMode: BoundedChannelFullMode.Wait,
            instrumentation: CreateRecordingInstrumentation(counters));
        using CancellationTokenSource cts = new();
        CancellationToken token = cancellableToken ? cts.Token : CancellationToken.None;
        await WriteOnceAsync(bus, "PublishRaw"); // loop never started: this message keeps the whole byte budget

        Task[] waiting = [.. Enumerable.Range(0, 4).Select(_ => WriteOnceAsync(bus, "PublishRaw", token))];
        waiting.Should().OnlyContain(t => !t.IsCompleted, "the byte budget is exhausted");

        await bus.DisposeAsync();

        await Task.WhenAny(Task.WhenAll(waiting), Task.Delay(TimeSpan.FromSeconds(5), CancellationToken.None));

        waiting.Should().OnlyContain(t => t.IsCompleted, "a disposed bus must release every waiting publisher");
        waiting.Select(t => t.Exception?.InnerException).Should().AllBeOfType<ChannelClosedException>();
        bus.PendingBytes.Should().Be(3, "only the message that entered the channel is still counted");
        Volatile.Read(ref counters.PendingSum).Should().Be(1);
        Volatile.Read(ref counters.Published).Should().Be(1);
        counters.Rejected.Should().BeEmpty();
    }

    [Fact]
    public async Task PublishRawAsync_CancelledWritesRetriedWhileTransportIsBlocked_LeaveNothingBehind()
    {
        const int capacity = 10;
        PublishCounters counters = new();
        var (bus, adapter) = CreateBus(maxPendingPublishes: capacity, maxPendingBytes: 45,
            fullMode: BoundedChannelFullMode.Wait, instrumentation: CreateRecordingInstrumentation(counters));
        TaskCompletionSource transport = new(TaskCreationOptions.RunContinuationsAsynchronously);
        adapter.SendBatchAsync(Arg.Any<IReadOnlyList<OutboundMessage>>(), Arg.Any<CancellationToken>())
            .Returns(async _ =>
            {
                await transport.Task;
                return (IReadOnlyList<SendResult>)[];
            });
        bus.StartPublishing();

        await WriteOnceAsync(bus, "PublishRaw"); // taken by the loop, which then waits for the transport
        await WaitUntilAsync(() => SentCount(adapter) == 1, TimeSpan.FromSeconds(5));
        for (int i = 0; i < capacity; i++)
            await WriteOnceAsync(bus, "PublishRaw"); // channel full

        for (int attempt = 0; attempt < 50; attempt++)
        {
            using CancellationTokenSource cts = new();
            Task write = WriteOnceAsync(bus, "PublishRaw", cts.Token);
            write.IsCompleted.Should().BeFalse("the channel is full and the transport is blocked");
            await cts.CancelAsync();
            Func<Task> act = () => write;
            await act.Should().ThrowAsync<OperationCanceledException>();
            bus.PendingBytes.Should().Be(33, "a cancelled write gives its bytes back at once");
            bus.BlockedWriterCount.Should().Be(0);
        }

        Volatile.Read(ref counters.PendingSum).Should().Be(capacity + 1);

        transport.SetResult();
        await WaitUntilAsync(
            () => SentCount(adapter) == capacity + 1
                && Volatile.Read(ref counters.PendingSum) == 0
                && bus.PendingBytes == 0,
            TimeSpan.FromSeconds(5));
        SentCount(adapter).Should().Be(capacity + 1, "no cancelled write is sent");
        Volatile.Read(ref counters.PendingSum).Should().Be(0);
        bus.PendingBytes.Should().Be(0);
        Volatile.Read(ref counters.Published).Should().Be(capacity + 1);
        await bus.DisposeAsync();
    }

    [Fact]
    public async Task PublishRawAsync_CancelledWhileBlockedThenBusDisposed_KeepsOnlyTheAcceptedMessage()
    {
        PublishCounters counters = new();
        var (bus, _) = CreateBus(maxPendingPublishes: 1, fullMode: BoundedChannelFullMode.Wait,
            instrumentation: CreateRecordingInstrumentation(counters));
        await WriteOnceAsync(bus, "PublishRaw"); // loop never started: channel now full

        using CancellationTokenSource cts = new();
        Task cancelled = WriteOnceAsync(bus, "PublishRaw", cts.Token);
        cancelled.IsCompleted.Should().BeFalse("the write waits for space in the full channel");
        await cts.CancelAsync();
        Func<Task> act = () => cancelled;
        await act.Should().ThrowAsync<OperationCanceledException>();
        bus.PendingBytes.Should().Be(3);

        await bus.DisposeAsync();

        bus.PendingBytes.Should().Be(3);
        Volatile.Read(ref counters.PendingSum).Should().Be(1);
        Volatile.Read(ref counters.Published).Should().Be(1);
        counters.Rejected.Should().BeEmpty();
    }

    [Fact]
    public async Task PublishRawAsync_CancellationRacesThePublisherLoop_CancelledWritesAreNeverSent()
    {
        const int writes = 2_000;
        PublishCounters counters = new();
        var (bus, adapter) = CreateBus(maxPendingPublishes: 2, fullMode: BoundedChannelFullMode.Wait,
            instrumentation: CreateRecordingInstrumentation(counters));
        ConcurrentQueue<int> sent = [];
        RecordSentIds(adapter, sent);
        bus.StartPublishing();

        bool[] succeeded = await Task.WhenAll(Enumerable.Range(0, writes).Select(i => Task.Run(async () =>
        {
            using CancellationTokenSource cts = new();
            Task write = bus.PublishRawAsync(BitConverter.GetBytes(i), "application/octet-stream", cts.Token);
            if (i % 2 == 0)
                await cts.CancelAsync(); // races the publisher loop reading this very write
            try
            {
                await write;
                return true;
            }
            catch (OperationCanceledException)
            {
                return false;
            }
        }, CancellationToken.None)));

        await WaitUntilAsync(
            () => Volatile.Read(ref counters.PendingSum) == 0 && bus.PendingBytes == 0, TimeSpan.FromSeconds(30));
        sent.Order().Should().Equal(Enumerable.Range(0, writes).Where(i => succeeded[i]),
            "every successful write is sent exactly once and no cancelled write is sent");
        Volatile.Read(ref counters.PendingSum).Should().Be(0);
        bus.PendingBytes.Should().Be(0);
        bus.BlockedWriterCount.Should().Be(0);
        await bus.DisposeAsync();
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public async Task PublishRawAsync_DisposeRacesActiveWritersWhileTheLoopRuns_SuccessIffSent(int variant)
    {
        const int iterations = 40;
        const int writers = 24;
        for (int iteration = 0; iteration < iterations; iteration++)
        {
            PublishCounters counters = new();
            // variant 0: byte budget never limits; 1: tight byte budget as well; 2: cancellable tokens that fire.
            var (bus, adapter) = CreateBus(maxPendingPublishes: 3, maxPendingBytes: variant == 1 ? 24 : 1 << 20,
                fullMode: BoundedChannelFullMode.Wait, instrumentation: CreateRecordingInstrumentation(counters));
            ConcurrentQueue<int> sent = [];
            RecordSentIds(adapter, sent, delayMs: 1);
            bus.StartPublishing();

            ConcurrentQueue<int> succeeded = [];
            int nextId = 0;
            using CancellationTokenSource stop = new();
            Task[] tasks = [.. Enumerable.Range(0, writers).Select(w => Task.Run(async () =>
            {
                while (!stop.IsCancellationRequested)
                {
                    int id = Interlocked.Increment(ref nextId);
                    using CancellationTokenSource cts = new();
                    if (variant == 2 && w % 3 == 0)
                        cts.CancelAfter(TimeSpan.FromMilliseconds(1));
                    try
                    {
                        await bus.PublishRawAsync(BitConverter.GetBytes(id), "application/octet-stream", cts.Token);
                        succeeded.Enqueue(id);
                    }
                    catch (OperationCanceledException)
                    {
                    }
                    catch (ChannelClosedException)
                    {
                        return;
                    }
                    catch (ObjectDisposedException)
                    {
                        return;
                    }
                }
            }, CancellationToken.None))];

            await Task.Delay(2 + iteration % 7, CancellationToken.None);
            await bus.DisposeAsync();
            await stop.CancelAsync();
            await Task.WhenAll(tasks).WaitAsync(TimeSpan.FromSeconds(20), CancellationToken.None);

            sent.Order().Should().Equal(succeeded.Order(),
                $"a write succeeded iff it was sent (variant {variant}, iteration {iteration})");
            bus.PendingBytes.Should().Be(0);
            Volatile.Read(ref counters.PendingSum).Should().Be(0);
            bus.BlockedWriterCount.Should().Be(0);
        }
    }

    [Fact]
    public async Task PublishRawAsync_WriterArrivingUnderContinuousLoad_CompletesPromptly()
    {
        PublishCounters counters = new();
        var (bus, adapter) = CreateBus(maxPendingPublishes: 4, fullMode: BoundedChannelFullMode.Wait,
            instrumentation: CreateRecordingInstrumentation(counters));
        adapter.SendBatchAsync(Arg.Any<IReadOnlyList<OutboundMessage>>(), Arg.Any<CancellationToken>())
            .Returns(async _ =>
            {
                await Task.Delay(2, CancellationToken.None);
                return (IReadOnlyList<SendResult>)[];
            });
        bus.StartPublishing();

        using CancellationTokenSource stop = new();
        Task[] competitors = [.. Enumerable.Range(0, 64).Select(_ => Task.Run(async () =>
        {
            while (!stop.IsCancellationRequested)
                await bus.PublishRawAsync(RawPayload, "application/octet-stream", CancellationToken.None);
        }, CancellationToken.None))];

        await Task.Delay(500, CancellationToken.None);
        List<double> latencies = [];
        for (int i = 0; i < 20; i++)
        {
            long start = Stopwatch.GetTimestamp();
            await bus.PublishRawAsync(RawPayload, "application/octet-stream", CancellationToken.None);
            latencies.Add(Stopwatch.GetElapsedTime(start).TotalMilliseconds);
            await Task.Delay(20, CancellationToken.None);
        }

        await stop.CancelAsync();
        await Task.WhenAll(competitors);
        latencies.Max().Should().BeLessThan(
            2_000, "a late writer queues behind the writers already waiting, not behind new ones");
        await bus.DisposeAsync();
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    [InlineData(6)]
    [InlineData(7)]
    public async Task DisposeAsync_WithExhaustedByteBudgetAndBlockedWriters_NeverHangs(int run)
    {
        const int disposals = 300;
        for (int i = 0; i < disposals; i++)
        {
            PublishCounters counters = new();
            var (bus, _) = CreateBus(maxPendingPublishes: 1, maxPendingBytes: 6, fullMode: BoundedChannelFullMode.Wait,
                instrumentation: CreateRecordingInstrumentation(counters));
            using CancellationTokenSource cts = new();
            await WriteOnceAsync(bus, "PublishRaw"); // fills the channel; 3 of 6 bytes
            List<Task> waiting = [];
            for (int w = 0; w < 6; w++)
            {
                // The second write blocks on the full channel (6 of 6 bytes), the rest on the exhausted budget.
                CancellationToken token = w % 2 == 0 ? cts.Token : CancellationToken.None;
                waiting.Add(WriteOnceAsync(bus, "PublishRaw", token));
            }

            Task dispose = (i + run) % 2 == 0
                ? bus.DisposeAsync().AsTask()
                : Task.Run(() => bus.DisposeAsync().AsTask(), CancellationToken.None);
            await dispose.WaitAsync(TimeSpan.FromSeconds(10), CancellationToken.None);
            Task all = Task.WhenAll(waiting);
            try
            {
                await all.WaitAsync(TimeSpan.FromSeconds(10), CancellationToken.None);
            }
            catch (ChannelClosedException)
            {
            }

            waiting.Should().OnlyContain(t => t.IsFaulted && t.Exception!.InnerException is ChannelClosedException);
            bus.PendingBytes.Should().Be(3);
            Volatile.Read(ref counters.PendingSum).Should().Be(1);
            bus.BlockedWriterCount.Should().Be(0);
        }
    }

    /// <summary>Reads the process-wide heap size, so it runs in the non-parallel allocation collection.</summary>
    [Collection(AllocationGateIsolation.Name)]
    public sealed class StalledTransportMemoryTests
    {
        [Fact]
        public async Task PublishRawAsync_CancelledRetriesWhileTransportIsStalled_KeepMemoryBounded()
        {
            const int retries = 100_000;
            const int capacity = 10;
            var (bus, adapter) = CreateBus(maxPendingPublishes: capacity, maxPendingBytes: 1 << 20,
                fullMode: BoundedChannelFullMode.Wait);
            TaskCompletionSource transport = new(TaskCreationOptions.RunContinuationsAsynchronously);
            adapter.SendBatchAsync(Arg.Any<IReadOnlyList<OutboundMessage>>(), Arg.Any<CancellationToken>())
                .Returns(async _ =>
                {
                    await transport.Task;
                    return (IReadOnlyList<SendResult>)[];
                });
            bus.StartPublishing();
            await WriteOnceAsync(bus, "PublishRaw");
            await WaitUntilAsync(() => SentCount(adapter) == 1, TimeSpan.FromSeconds(5));
            for (int i = 0; i < capacity; i++)
                await WriteOnceAsync(bus, "PublishRaw");

            async Task RetryAsync(int count)
            {
                for (int i = 0; i < count; i++)
                {
                    using CancellationTokenSource cts = new();
                    // Every other retry has an empty body, which the byte budget cannot bound.
                    Task write = bus.PublishRawAsync(
                        i % 2 == 0 ? ReadOnlyMemory<byte>.Empty : RawPayload, "application/octet-stream", cts.Token);
                    await cts.CancelAsync();
                    try
                    {
                        await write;
                        Assert.Fail("the channel is full and the transport is stalled");
                    }
                    catch (OperationCanceledException)
                    {
                    }
                }
            }

            await RetryAsync(2_000); // warm-up
            await RetryAsync(retries);
            long afterFirst = GC.GetTotalMemory(forceFullCollection: true);
            await RetryAsync(retries);
            long afterSecond = GC.GetTotalMemory(forceFullCollection: true);

            // A leak grows with every retry: a retained waiter is about 0.3 KB, so 30 MB per step. The heap size is
            // read inside a busy test process, whose own noise is several MB, hence a bound of 20 MB.
            long secondStep = afterSecond - afterFirst;
            secondStep.Should().BeLessThan(20_000_000, "no cancelled write may stay behind");
            bus.BlockedWriterCount.Should().Be(0);
            bus.PendingBytes.Should().Be(33);

            transport.SetResult();
            await WaitUntilAsync(() => bus.PendingBytes == 0, TimeSpan.FromSeconds(5));
            bus.PendingBytes.Should().Be(0);
            await bus.DisposeAsync();
        }
    }

    private static Task PublishIdAsync(BareWireBus bus, int id) =>
        bus.PublishRawAsync(BitConverter.GetBytes(id), "application/octet-stream", CancellationToken.None);

    [Theory]
    [InlineData(1, 1)]
    [InlineData(1, 4)]
    [InlineData(2, 4)]
    [InlineData(4, 16)]
    public async Task PublishRawAsync_CallerAwaitsEachPublish_MessagesAreSentInCallOrder(int capacity, int callers)
    {
        int perCaller = 200_000 / callers;
        RecordingTransportAdapter transport = new();
        var (bus, _) = CreateBus(maxPendingPublishes: capacity, transport: transport);
        bus.StartPublishing();

        await Task.WhenAll(Enumerable.Range(0, callers).Select(caller => Task.Run(async () =>
        {
            for (int i = 0; i < perCaller; i++)
                await PublishIdAsync(bus, (caller << 24) | i);
        }, CancellationToken.None)));
        await bus.DisposeAsync();

        transport.SentIds.Should().HaveCount(perCaller * callers);
        int[] next = new int[callers];
        int outOfOrder = transport.SentIds.Count(id => (id & 0xFFFFFF) != next[id >> 24]++);
        outOfOrder.Should().Be(0, "a caller that awaits each publish must see its messages sent in that order");
    }

    [Fact]
    public async Task PublishRawAsync_NewWriterWhileOthersAreQueued_NeverOvertakesThem()
    {
        const int writes = 200_000;
        const int burst = 32;
        RecordingTransportAdapter transport = new();
        var (bus, _) = CreateBus(maxPendingPublishes: 1, transport: transport);
        bus.StartPublishing();

        // One caller starts a burst without awaiting, so its calls arrive in id order while the running loop keeps
        // freeing channel slots that a new writer could take before the queued ones.
        Task[] pending = new Task[burst];
        for (int id = 0; id < writes; id++)
        {
            pending[id % burst] = PublishIdAsync(bus, id);
            if (id % burst == burst - 1)
                await Task.WhenAll(pending);
        }

        await bus.DisposeAsync();

        transport.SentIds.Should().HaveCount(writes);
        int next = 0;
        int outOfOrder = transport.SentIds.Count(id => id != next++);
        outOfOrder.Should().Be(0, "a new writer queues behind the writers already waiting");
    }

    [Fact]
    public async Task PublishRawAsync_ManyBlockedWritesSharingOneLongLivedToken_AreReleasedWhenTheyComplete()
    {
        const int writes = 1_000;
        using CancellationTokenSource longLived = new();
        var (bus, _) = CreateBus(maxPendingPublishes: 1, transport: new RecordingTransportAdapter());

        WeakReference[] bodies = await PublishBlockedAsync(bus, writes, longLived.Token);
        await WaitUntilAsync(() => bus.PendingBytes == 0, TimeSpan.FromSeconds(5));

        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        // The publisher loop may still hold its last batch (at most 64 messages). A token that keeps its writes holds
        // all 999 of them.
        bodies.Count(static b => b.IsAlive).Should()
            .BeLessThan(100, "a live token must not keep the writes that used it");
        GC.KeepAlive(longLived);
        await bus.DisposeAsync();

        static async Task<WeakReference[]> PublishBlockedAsync(BareWireBus bus, int writes, CancellationToken token)
        {
            WeakReference[] bodies = new WeakReference[writes];
            Task[] inFlight = new Task[writes];
            for (int id = 0; id < writes; id++)
            {
                byte[] body = BitConverter.GetBytes(id);
                bodies[id] = new WeakReference(body);
                inFlight[id] = bus.PublishRawAsync(body, "application/octet-stream", token);
            }

            // Loop not started: the first write fills the channel, every other one is blocked.
            inFlight.Count(static t => !t.IsCompleted).Should().Be(writes - 1);
            bus.StartPublishing();
            await Task.WhenAll(inFlight);
            return bodies;
        }
    }

    [Fact]
    public async Task DisposeAsync_WriteArrivingDuringTheDrain_SucceedsOnlyWhenSent()
    {
        TimeSpan limit = TimeSpan.FromSeconds(10);
        TaskCompletionSource firstSend = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource aborted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource lateWriteDone = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource lateAtGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        using ManualResetEventSlim drainEntered = new();
        using ManualResetEventSlim lateGate = new();
        Task? late = null;
        int sends = 0;
        int activities = 0;
        bool interleaved = false;

        // The second publish stops past the disposed check and before its write.
        IBareWireInstrumentation instrumentation = Substitute.For<IBareWireInstrumentation>();
        instrumentation.StartPublishActivity(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<Guid>()).Returns(_ =>
        {
            if (Interlocked.Increment(ref activities) == 2)
            {
                lateAtGate.SetResult();
                lateGate.Wait(limit);
            }

            return (Activity?)null;
        });

        RecordingTransportAdapter transport = new();
        transport.OnSend = async ct =>
        {
            if (Interlocked.Increment(ref sends) > 1)
            {
                // The drain: it has already found the channel empty.
                drainEntered.Set();
                await lateWriteDone.Task;
                return;
            }

            // Runs inside DisposeAsync, while it cancels the publisher loop.
            ct.Register(() =>
            {
                aborted.SetCanceled(ct);
                bool entered = drainEntered.Wait(limit);
                lateGate.Set();
                interleaved = entered && ((IAsyncResult)late!).AsyncWaitHandle.WaitOne(limit);
                lateWriteDone.SetResult();
            });
            firstSend.SetResult();
            await aborted.Task;
        };

        var (bus, _) = CreateBus(maxPendingPublishes: 10, instrumentation: instrumentation, transport: transport);
        bus.StartPublishing();
        await PublishIdAsync(bus, 1);
        await firstSend.Task.WaitAsync(limit);
        late = Task.Run(() => PublishIdAsync(bus, 2), CancellationToken.None);
        await lateAtGate.Task.WaitAsync(limit);

        await bus.DisposeAsync();

        interleaved.Should().BeTrue("the late write must finish while the drain is running");
        transport.SentIds.Should().HaveCount(late.IsCompletedSuccessfully ? 2 : 1,
            "a publish succeeds only when its message is sent");
        late.Exception!.InnerException.Should().BeOfType<ChannelClosedException>();
        bus.PendingBytes.Should().Be(0);
    }

    private sealed class CapturingLogger : ILogger<BareWireBus>
    {
        private int _warnings;
        private int _byteAlerts;

        public bool WarningLogged => Warnings > 0;

        public int Warnings => Volatile.Read(ref _warnings);

        public int ByteAlerts => Volatile.Read(ref _byteAlerts);

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel, EventId eventId, TState state,
            Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel != LogLevel.Warning)
                return;

            Interlocked.Increment(ref _warnings);
            if (formatter(state, exception).Contains("byte", StringComparison.Ordinal))
                Interlocked.Increment(ref _byteAlerts);
        }
    }
}
