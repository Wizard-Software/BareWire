using System.Buffers;
using System.Collections.Concurrent;
using System.Reflection;
using System.Threading.Channels;
using AwesomeAssertions;
using BareWire.Abstractions;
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
        int payloadBytes = 0)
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
            adapter,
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
        // Arrange: 1-byte limit, Wait mode. 10-byte payload exceeds limit → blocks → cancelled.
        var (bus, _) = CreateBus(maxPendingBytes: 1, fullMode: BoundedChannelFullMode.Wait);

        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));
        byte[] payload = new byte[10];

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

    private sealed class PublishCounters
    {
        public int PendingSum;
        public int Published;
        public readonly ConcurrentQueue<(string Endpoint, string MessageType)> Rejected = new();
    }

    private static IBareWireInstrumentation CreateRecordingInstrumentation(PublishCounters counters)
    {
        IBareWireInstrumentation instrumentation = Substitute.For<IBareWireInstrumentation>();
        instrumentation.When(i => i.RecordPublishPending(Arg.Any<string>(), Arg.Any<int>()))
            .Do(ci => Interlocked.Add(ref counters.PendingSum, ci.ArgAt<int>(1)));
        instrumentation.When(i => i.RecordPublish(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<int>()))
            .Do(_ => Interlocked.Increment(ref counters.Published));
        instrumentation.When(i => i.RecordPublishRejected(Arg.Any<string>(), Arg.Any<string>()))
            .Do(ci => counters.Rejected.Enqueue((ci.ArgAt<string>(0), ci.ArgAt<string>(1))));
        return instrumentation;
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
    private static Task RespondOnceAsync(IResponseSendEndpoint replyEndpoint, bool raw) =>
        raw
            ? replyEndpoint.SendRawResponseAsync(RawPayload, "application/octet-stream", headerContributor: null)
            : replyEndpoint.SendResponseAsync(new BusTestMessage("response"));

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

    [Theory]
    [InlineData(BoundedChannelFullMode.DropNewest)]
    [InlineData(BoundedChannelFullMode.DropOldest)]
    public async Task ResponsePath_BusDisposedWithBufferedResponse_ForgetsTheResponse(BoundedChannelFullMode fullMode)
    {
        var (bus, _) = CreateBus(maxPendingPublishes: 1, fullMode: fullMode, payloadBytes: 3);
        var replyEndpoint = (IResponseSendEndpoint)await bus.GetSendEndpoint(
            new Uri("rabbitmq://localhost/bw.reply.client-1"));

        await RespondOnceAsync(replyEndpoint, raw: false); // loop never started: the response stays buffered
        bus.BufferedResponseCount.Should().Be(1);

        await bus.DisposeAsync();

        bus.BufferedResponseCount.Should().Be(0);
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

    private sealed class CapturingLogger : ILogger<BareWireBus>
    {
        public bool WarningLogged { get; private set; }
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel, EventId eventId, TState state,
            Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel == LogLevel.Warning)
                WarningLogged = true;
        }
    }
}
