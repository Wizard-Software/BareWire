using System.Buffers;
using System.Diagnostics;
using System.Reflection;
using System.Threading.Channels;
using AwesomeAssertions;
using BareWire.Abstractions;
using BareWire.Abstractions.Exceptions;
using BareWire.Abstractions.Observability;
using BareWire.Abstractions.Routing;
using BareWire.Abstractions.Serialization;
using BareWire.Abstractions.Transport;
using BareWire.Bus;
using BareWire.FlowControl;
using BareWire;
using BareWire.Pipeline;
using BareWire.UnitTests.Abstractions;
using BareWire.Serialization;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace BareWire.UnitTests.Core.Bus;

// Must be public for NSubstitute to proxy IConsumer<BusTestMessage>.
public sealed record BusTestMessage(string Value);

public sealed class BareWireBusTests
{
    // ── Helpers ───────────────────────────────────────────────────────────────

    private static int SendEndpointCacheCount(BareWireBus bus)
    {
        FieldInfo field = typeof(BareWireBus).GetField("_sendEndpoints", BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException("BareWireBus._sendEndpoints was not found.");
        return ((System.Collections.Concurrent.ConcurrentDictionary<Uri, ISendEndpoint>)field.GetValue(bus)!).Count;
    }

    private static (BareWireBus Bus, ITransportAdapter Adapter, IMessageSerializer Serializer)
        CreateBus(
            int maxPendingPublishes = 1_000,
            BoundedChannelFullMode fullMode = BoundedChannelFullMode.Wait,
            IRoutingKeyResolver? routingKeyResolver = null,
            TimeSpan? publisherRetryInitialDelay = null,
            int? publisherMaxSendAttempts = null,
            TimeSpan? shutdownDrainTimeout = null,
            IBareWireInstrumentation? instrumentation = null,
            long? maxPendingBytes = null,
            IMessageSerializer? serializer = null)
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

        if (serializer is null)
        {
            serializer = Substitute.For<IMessageSerializer>();
            serializer.ContentType.Returns("application/json");
            serializer.When(s => s.Serialize(Arg.Any<BusTestMessage>(), Arg.Any<IBufferWriter<byte>>()))
                      .Do(_ => { /* no-op */ });
        }

        IDeserializerResolver deserializerResolver = Substitute.For<IDeserializerResolver>();

        MiddlewareChain chain = new([]);
        MessagePipeline pipeline = new(chain, deserializerResolver, NullLogger<MessagePipeline>.Instance, new NullInstrumentation());
        FlowController flowController = new(NullLogger<FlowController>.Instance);

        PublishFlowControlOptions options = new()
        {
            MaxPendingPublishes = maxPendingPublishes,
            FullMode = fullMode,
        };
        if (maxPendingBytes is { } bytes)
        {
            options.MaxPendingBytes = bytes;
        }

        BareWireBus bus = new(
            adapter,
            new DefaultSerializerResolver(serializer),
            pipeline,
            flowController,
            options,
            NullLogger<BareWireBus>.Instance,
            instrumentation ?? new NullInstrumentation(),
            routingKeyResolver: routingKeyResolver,
            publisherRetryInitialDelay: publisherRetryInitialDelay,
            publisherMaxSendAttempts: publisherMaxSendAttempts,
            shutdownDrainTimeout: shutdownDrainTimeout);

        return (bus, adapter, serializer);
    }

    // Thread-safe capture of SendBatchAsync batches; the publish pump calls the adapter on a
    // thread-pool thread, so tests must never read a plain List<T> written by the pump.
    private sealed class BatchCapture
    {
        private readonly Lock _gate = new();
        private readonly List<IReadOnlyList<OutboundMessage>> _batches = [];

        // Snapshot copy taken under the lock.
        public IReadOnlyList<OutboundMessage>[] Batches
        {
            get
            {
                lock (_gate)
                {
                    return _batches.ToArray();
                }
            }
        }

        // Wires adapter.SendBatchAsync to record each batch and acknowledge every message.
        public static BatchCapture Attach(ITransportAdapter adapter, TimeSpan? sendDelay = null)
        {
            BatchCapture capture = new();
            adapter.SendBatchAsync(
                    Arg.Any<IReadOnlyList<OutboundMessage>>(),
                    Arg.Any<CancellationToken>())
                   .Returns(callInfo => capture.RecordAsync(
                       callInfo.ArgAt<IReadOnlyList<OutboundMessage>>(0),
                       sendDelay,
                       callInfo.ArgAt<CancellationToken>(1)));
            return capture;
        }

        // Polls every 10 ms until at least `expected` batches are captured or the timeout elapses;
        // returns the snapshot either way so the caller's assertion reports the real count.
        public async Task<IReadOnlyList<OutboundMessage>[]> WaitForBatchesAsync(
            int expected = 1, int timeoutMs = 5_000)
        {
            await WaitUntilAsync(() => Batches.Length >= expected, timeoutMs);
            return Batches;
        }

        private async Task<IReadOnlyList<SendResult>> RecordAsync(
            IReadOnlyList<OutboundMessage> messages, TimeSpan? sendDelay, CancellationToken cancellationToken)
        {
            if (sendDelay is { } delay)
            {
                await Task.Delay(delay, cancellationToken);
            }

            lock (_gate)
            {
                _batches.Add(messages);
            }

            return messages.Select(static _ => new SendResult(true, 0UL)).ToList();
        }
    }

    // Polls `condition` every 10 ms until it holds or the timeout elapses; never throws on timeout so the
    // caller's own assertion reports the failure.
    private static async Task WaitUntilAsync(Func<bool> condition, int timeoutMs = 5_000)
    {
        DateTime deadline = DateTime.UtcNow + TimeSpan.FromMilliseconds(timeoutMs);
        while (DateTime.UtcNow < deadline)
        {
            if (condition())
            {
                return;
            }

            await Task.Delay(10);
        }
    }

    // Recorded RecordPublishPending calls in call order.
    private static List<(string Endpoint, int Delta)> PendingDeltas(IBareWireInstrumentation instrumentation)
        => instrumentation.ReceivedCalls()
            .Where(static call => call.GetMethodInfo().Name == nameof(IBareWireInstrumentation.RecordPublishPending))
            .Select(static call => call.GetArguments())
            .Select(static args => ((string)args[0]!, (int)args[1]!))
            .ToList();

    // Makes the substitute serializer write `count` bytes (allocation happens in the test only).
    private static void WriteBytes(IMessageSerializer serializer, int count)
        => serializer.When(s => s.Serialize(Arg.Any<BusTestMessage>(), Arg.Any<IBufferWriter<byte>>()))
            .Do(call => call.ArgAt<IBufferWriter<byte>>(1).Write(new byte[count]));

    // Allocation guards hold only for the JIT-optimized (Release) build: an unoptimized BareWire keeps its
    // async state machines on the heap (measured 200 B per raw send in Debug against 56 B in Release).
    private static void SkipUnlessBareWireIsOptimized()
        => Assert.SkipWhen(
            typeof(BareWireBus).Assembly.GetCustomAttribute<DebuggableAttribute>()?.IsJITOptimizerDisabled == true,
            "Allocation guard runs only against a JIT-optimized BareWire build; run with -c Release.");

    // Writes a fixed payload from a static array, so serialization itself allocates nothing per call.
    private sealed class ZeroAllocationSerializer : IMessageSerializer
    {
        private static readonly byte[] Payload = new byte[16];

        public string ContentType => "application/octet-stream";

        public void Serialize<T>(T message, IBufferWriter<byte> output) where T : class
            => output.Write(Payload);
    }

    // The cheapest of three rounds: the runtime sometimes allocates a few KB once on the measuring thread. Anything the
    // calls themselves allocate shows up in every round.
    private static long AllocatedBytesPerCall(Action<int> makeCalls)
    {
        const int callsPerRound = 300;
        long lowest = long.MaxValue;
        for (int round = 0; round < 3; round++)
        {
            long before = GC.GetAllocatedBytesForCurrentThread();
            makeCalls(callsPerRound);
            lowest = Math.Min(lowest, (GC.GetAllocatedBytesForCurrentThread() - before) / callsPerRound);
        }

        return lowest;
    }

    private static void SendSynchronously(
        ISendEndpoint endpoint, ReadOnlyMemory<byte> payload, string contentType, int count)
    {
        for (int i = 0; i < count; i++)
        {
            Task send = endpoint.SendRawAsync(payload, contentType, CancellationToken.None);
            if (!send.IsCompletedSuccessfully)
            {
                throw new InvalidOperationException("A send suspended; the allocation measurement needs synchronous sends.");
            }
        }
    }

    private static void PublishRawSynchronously(
        BareWireBus bus, ReadOnlyMemory<byte> payload, string contentType, int count)
    {
        for (int i = 0; i < count; i++)
        {
            Task publish = bus.PublishRawAsync(payload, contentType, CancellationToken.None);
            if (!publish.IsCompletedSuccessfully)
            {
                throw new InvalidOperationException(
                    "A publish suspended; the allocation measurement needs synchronous publishes.");
            }
        }
    }

    private static void SendTypedSynchronously(ISendEndpoint endpoint, BusTestMessage message, int count)
    {
        for (int i = 0; i < count; i++)
        {
            Task send = endpoint.SendAsync(message, CancellationToken.None);
            if (!send.IsCompletedSuccessfully)
            {
                throw new InvalidOperationException("A send suspended; the allocation measurement needs synchronous sends.");
            }
        }
    }

    // ── BusId ─────────────────────────────────────────────────────────────────

    [Fact]
    public void BusId_IsUnique()
    {
        var (bus1, _, _) = CreateBus();
        var (bus2, _, _) = CreateBus();

        bus1.BusId.Should().NotBe(bus2.BusId);
        bus1.BusId.Should().NotBe(Guid.Empty);
    }

    // ── Send accounting ──────────────────────────────────────────────────────

    [Fact]
    public async Task SendAsync_WhenSent_PendingNetsToZeroAndRecordsPublish()
    {
        IBareWireInstrumentation instrumentation = Substitute.For<IBareWireInstrumentation>();
        var (bus, adapter, serializer) = CreateBus(instrumentation: instrumentation);
        WriteBytes(serializer, 9);
        BatchCapture capture = BatchCapture.Attach(adapter);
        bus.StartPublishing();
        ISendEndpoint endpoint = await bus.GetSendEndpoint(new Uri("queue://localhost/reply-q"), CancellationToken.None);

        await endpoint.SendAsync(new BusTestMessage("x"), CancellationToken.None);
        await capture.WaitForBatchesAsync();
        await WaitUntilAsync(() => PendingDeltas(instrumentation).Count == 2 && bus.PendingBytes == 0);

        PendingDeltas(instrumentation).Should().Equal(("reply-q", 1), ("reply-q", -1));
        bus.PendingBytes.Should().Be(0);
        instrumentation.Received(1).RecordPublish("reply-q", nameof(BusTestMessage), 9);
        await bus.DisposeAsync();
    }

    [Fact]
    public async Task RespondAsync_ToTwoReplyQueues_RecordsPublishUnderOneBoundedTag()
    {
        IBareWireInstrumentation instrumentation = Substitute.For<IBareWireInstrumentation>();
        var (bus, adapter, serializer) = CreateBus(instrumentation: instrumentation);
        WriteBytes(serializer, 9);
        BatchCapture.Attach(adapter);
        bus.StartPublishing();

        foreach (string replyTo in new[] { "amq.gen-a", "bw.reply.b" })
        {
            var ctx = new RespondTestableConsumeContext(
                Guid.NewGuid(), correlationId: null, conversationId: null, sourceAddress: null,
                destinationAddress: null, sentTime: null,
                headers: new Dictionary<string, string> { ["ReplyTo"] = replyTo },
                contentType: null, rawBody: default, publishEndpoint: bus, sendEndpointProvider: bus);
            await ctx.RespondAsync(new BusTestMessage("r"), CancellationToken.None);
        }

        await WaitUntilAsync(() => PendingDeltas(instrumentation).Count == 4 && bus.PendingBytes == 0);
        instrumentation.Received(2).RecordPublish(BareWireBus.ResponseEndpointTag, nameof(BusTestMessage), 9);
        instrumentation.DidNotReceive().RecordPublish("amq.gen-a", Arg.Any<string>(), Arg.Any<int>());
        instrumentation.DidNotReceive().RecordPublish("bw.reply.b", Arg.Any<string>(), Arg.Any<int>());
        PendingDeltas(instrumentation).Should()
            .OnlyContain(static d => d.Endpoint == BareWireBus.ResponseEndpointTag);
        PendingDeltas(instrumentation).Sum(static d => d.Delta).Should().Be(0);
        await bus.DisposeAsync();
    }

    [Fact]
    public async Task SendRawResponseAsync_WhenSent_RecordsPublishAndPendingUnderOneBoundedTag()
    {
        IBareWireInstrumentation instrumentation = Substitute.For<IBareWireInstrumentation>();
        var (bus, adapter, _) = CreateBus(instrumentation: instrumentation);
        BatchCapture.Attach(adapter);
        bus.StartPublishing();
        var endpoint = (IResponseSendEndpoint)await bus.GetSendEndpoint(
            new Uri("queue://localhost/mt-reply"), CancellationToken.None);

        await endpoint.SendRawResponseAsync(new byte[9], "application/vnd.masstransit+json",
            headerContributor: null, CancellationToken.None);

        await WaitUntilAsync(() => PendingDeltas(instrumentation).Count == 2 && bus.PendingBytes == 0);
        instrumentation.Received(1).RecordPublish(BareWireBus.ResponseEndpointTag, "raw", 9);
        PendingDeltas(instrumentation).Should().Equal(
            (BareWireBus.ResponseEndpointTag, 1), (BareWireBus.ResponseEndpointTag, -1));
        await bus.DisposeAsync();
    }

    [Fact]
    public async Task SendRawAsync_WhenSent_PendingNetsToZeroAndRecordsPublish()
    {
        IBareWireInstrumentation instrumentation = Substitute.For<IBareWireInstrumentation>();
        var (bus, adapter, _) = CreateBus(instrumentation: instrumentation);
        BatchCapture capture = BatchCapture.Attach(adapter);
        bus.StartPublishing();
        ISendEndpoint endpoint = await bus.GetSendEndpoint(new Uri("queue://localhost/reply-q"), CancellationToken.None);

        await endpoint.SendRawAsync(new byte[9], "application/octet-stream", CancellationToken.None);
        await capture.WaitForBatchesAsync();
        await WaitUntilAsync(() => PendingDeltas(instrumentation).Count == 2 && bus.PendingBytes == 0);

        PendingDeltas(instrumentation).Should().Equal(("reply-q", 1), ("reply-q", -1));
        bus.PendingBytes.Should().Be(0);
        instrumentation.Received(1).RecordPublish("reply-q", "raw", 9);
        await bus.DisposeAsync();
    }

    [Fact]
    public async Task SendAsync_WhenByteBudgetExhausted_WaitsUntilPublisherDrains()
    {
        var (bus, adapter, serializer) = CreateBus(maxPendingBytes: 16);
        WriteBytes(serializer, 9);
        BatchCapture.Attach(adapter);
        ISendEndpoint endpoint = await bus.GetSendEndpoint(new Uri("queue://localhost/reply-q"), CancellationToken.None);
        await endpoint.SendAsync(new BusTestMessage("1"), CancellationToken.None);

        Task second = endpoint.SendAsync(new BusTestMessage("2"), CancellationToken.None);
        second.IsCompleted.Should().BeFalse("the byte budget is exhausted until the publisher drains");

        bus.StartPublishing();
        await second.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        await bus.DisposeAsync();
    }

    [Fact]
    public async Task SendAsync_AfterBusDisposed_ThrowsObjectDisposedException()
    {
        var (bus, _, _) = CreateBus();
        ISendEndpoint endpoint = await bus.GetSendEndpoint(new Uri("queue://localhost/reply-q"), CancellationToken.None);
        await bus.DisposeAsync();

        Func<Task> act = () => endpoint.SendAsync(new BusTestMessage("x"), CancellationToken.None);

        await act.Should().ThrowAsync<ObjectDisposedException>();
    }

    [Fact]
    public async Task SendRawAsync_RepeatedOnCachedEndpoint_AllocatesOnlyTheOutboundMessage()
    {
        SkipUnlessBareWireIsOptimized();
        var (bus, adapter, _) = CreateBus(maxPendingPublishes: 10_000);
        BatchCapture.Attach(adapter);
        ISendEndpoint endpoint = await bus.GetSendEndpoint(new Uri("topic:orders"), CancellationToken.None);
        ReadOnlyMemory<byte> payload = new byte[16];
        const string contentType = "application/octet-stream";

        SendSynchronously(endpoint, payload, contentType, 1_100);

        Dictionary<string, string> headers = [];
        var holder = new OutboundMessage[1];
        long referenceBefore = GC.GetAllocatedBytesForCurrentThread();
        holder[0] = new OutboundMessage("orders", headers, payload, contentType);
        long outboundMessageBytes = GC.GetAllocatedBytesForCurrentThread() - referenceBefore;

        long bytesPerSend = AllocatedBytesPerCall(calls => SendSynchronously(endpoint, payload, contentType, calls));

        outboundMessageBytes.Should().BePositive();
        bytesPerSend.Should().BeLessThanOrEqualTo(outboundMessageBytes,
            "the byte budget, pending accounting, health check and RecordPublish add no allocation per send");
        await bus.DisposeAsync();
    }

    [Fact]
    public async Task PublishRawAsync_Repeated_AllocatesOnlyTheOutboundMessage()
    {
        SkipUnlessBareWireIsOptimized();
        var (bus, adapter, _) = CreateBus(maxPendingPublishes: 10_000);
        BatchCapture.Attach(adapter);
        ReadOnlyMemory<byte> payload = new byte[16];
        const string contentType = "application/octet-stream";

        PublishRawSynchronously(bus, payload, contentType, 1_100);

        Dictionary<string, string> headers = [];
        var holder = new OutboundMessage[1];
        long referenceBefore = GC.GetAllocatedBytesForCurrentThread();
        holder[0] = new OutboundMessage("", headers, payload, contentType);
        long outboundMessageBytes = GC.GetAllocatedBytesForCurrentThread() - referenceBefore;

        long bytesPerPublish = AllocatedBytesPerCall(
            calls => PublishRawSynchronously(bus, payload, contentType, calls));

        outboundMessageBytes.Should().BePositive();
        bytesPerPublish.Should().BeLessThanOrEqualTo(outboundMessageBytes,
            "the byte budget, pending accounting, health check and RecordPublish add no allocation per raw publish");
        await bus.DisposeAsync();
    }

    [Fact]
    public async Task SendAsync_RepeatedOnCachedEndpoint_AllocatesOnlyTheSerializedOutboundMessage()
    {
        SkipUnlessBareWireIsOptimized();
        var (bus, adapter, serializer) = CreateBus(
            maxPendingPublishes: 10_000, serializer: new ZeroAllocationSerializer());
        BatchCapture.Attach(adapter);
        ISendEndpoint endpoint = await bus.GetSendEndpoint(new Uri("topic:orders"), CancellationToken.None);
        var message = new BusTestMessage("x");

        SendTypedSynchronously(endpoint, message, 1_100);

        var sink = new OutboundMessage[1];
        long referenceBytesPerSend = AllocatedBytesPerCall(calls =>
        {
            for (int i = 0; i < calls; i++)
            {
                sink[0] = MessagePipeline.ProcessOutboundAsync(message, serializer, "orders", headers: null);
            }
        });
        long bytesPerSend = AllocatedBytesPerCall(calls => SendTypedSynchronously(endpoint, message, calls));

        referenceBytesPerSend.Should().BePositive();
        bytesPerSend.Should().BeLessThanOrEqualTo(referenceBytesPerSend,
            "the byte budget, pending accounting, health check and RecordPublish add no allocation per typed send");
        await bus.DisposeAsync();
    }

    /// <summary>
    /// Allocation guard for many writers blocked on a full channel in Wait mode. Runs in a non-parallel collection
    /// because it reads the process-wide allocation counter.
    /// </summary>
    [Collection(AllocationGateIsolation.Name)]
    public sealed class ManyBlockedWritersAllocationTests
    {
        private const int Writers = 1_024;
        private const int PerWriter = 32;
        private const long BudgetBytesPerMessage = 768;

        private static readonly IReadOnlyList<SendResult> s_noResults = [];

        private static async Task RunWritersAsync(
            BareWireBus bus, ReadOnlyMemory<byte> payload, CancellationToken token)
        {
            Task[] tasks = new Task[Writers];
            for (int w = 0; w < Writers; w++)
            {
                tasks[w] = Task.Run(async () =>
                {
                    for (int i = 0; i < PerWriter; i++)
                        await bus.PublishRawAsync(payload, "application/octet-stream", token);
                }, CancellationToken.None);
            }

            await Task.WhenAll(tasks);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task PublishRawAsync_ManyWritersBlockedInWaitMode_AllocatesBelowTheTargetPerMessage(
            bool cancellableToken)
        {
            SkipUnlessBareWireIsOptimized();
            using CancellationTokenSource cts = new();
            CancellationToken token = cancellableToken ? cts.Token : CancellationToken.None;
            var (bus, adapter, _) = CreateBus(maxPendingPublishes: 8);

            // A slow transport keeps the small channel full, so almost every writer waits for space.
            adapter.SendBatchAsync(Arg.Any<IReadOnlyList<OutboundMessage>>(), Arg.Any<CancellationToken>())
                .Returns(async _ =>
                {
                    await Task.Delay(1, CancellationToken.None);
                    return s_noResults;
                });
            bus.StartPublishing();
            ReadOnlyMemory<byte> payload = new byte[16];

            await RunWritersAsync(bus, payload, token); // warm-up: JIT, pools, thread-pool growth

            GC.Collect();
            long before = GC.GetTotalAllocatedBytes(precise: true);
            await RunWritersAsync(bus, payload, token);
            long after = GC.GetTotalAllocatedBytes(precise: true);

            long bytesPerMessage = (after - before) / (Writers * PerWriter);
            bytesPerMessage.Should().BeLessThan(BudgetBytesPerMessage,
                "blocked writers in Wait mode must not allocate a wait operation per wake-up");
            await bus.DisposeAsync();
        }
    }

    // ── PublishAsync ─────────────────────────────────────────────────────────

    [Fact]
    public async Task PublishAsync_DelegatesToPipeline()
    {
        var (bus, adapter, serializer) = CreateBus();
        bus.StartPublishing();

        BusTestMessage message = new("hello");
        await bus.PublishAsync(message, CancellationToken.None);

        serializer.Received(1).Serialize(message, Arg.Any<IBufferWriter<byte>>());

        await bus.DisposeAsync();
    }

    [Fact]
    public async Task PublishAsync_WritesToBoundedOutgoingChannel()
    {
        var (bus, adapter, _) = CreateBus();

        // Do NOT start publisher, so the channel accumulates messages.
        BusTestMessage message = new("test");

        await bus.PublishAsync(message, CancellationToken.None);

        // Channel should have at least one message queued (publisher not started, so nothing drains).
        // We verify the adapter was NOT called yet since publisher loop hasn't started.
        await adapter.DidNotReceive().SendBatchAsync(
            Arg.Any<IReadOnlyList<OutboundMessage>>(),
            Arg.Any<CancellationToken>());

        await bus.DisposeAsync();
    }

    [Fact]
    public async Task PublishAsync_WhenChannelFull_AppliesBackpressure()
    {
        // Use a tiny channel with DropWrite so we can observe full behaviour without blocking.
        var (bus, _, _) = CreateBus(maxPendingPublishes: 2, fullMode: BoundedChannelFullMode.DropWrite);

        // Do NOT start publisher — channel fills up immediately.
        await bus.PublishAsync(new BusTestMessage("1"), CancellationToken.None);
        await bus.PublishAsync(new BusTestMessage("2"), CancellationToken.None);

        // Third write: channel is full, DropWrite silently discards. The call should complete immediately.
        Func<Task> thirdWrite = async () => await bus.PublishAsync(new BusTestMessage("3"), CancellationToken.None);
        await thirdWrite.Should().NotThrowAsync();

        await bus.DisposeAsync();
    }

    // ── Publisher loop resilience ─────────────────────────────────────────────
    // A single transient transport failure must NOT permanently kill the background
    // publisher loop: the failed batch is retried with backoff and the message is still
    // delivered once the transport recovers (otherwise a transient broker outage becomes
    // a permanent publish outage, surfaced only at DisposeAsync).

    [Fact]
    public async Task PublisherLoop_WhenSendThrowsTransientlyOnce_RetriesAndDelivers()
    {
        // Arrange — adapter throws on the first send (simulating a transient broker outage),
        // then succeeds on the retry. Capture successful deliveries under a lock.
        var delivered = new List<OutboundMessage>();
        var gate = new object();
        int callCount = 0;

        var (bus, adapter, _) = CreateBus(publisherRetryInitialDelay: TimeSpan.FromMilliseconds(20));
        adapter.SendBatchAsync(
                Arg.Any<IReadOnlyList<OutboundMessage>>(),
                Arg.Any<CancellationToken>())
            .Returns(callInfo =>
            {
                int n = Interlocked.Increment(ref callCount);
                if (n == 1)
                {
                    throw new BareWireTransportException(
                        message: "transient outage",
                        transportName: "test",
                        endpointAddress: null);
                }

                var messages = callInfo.ArgAt<IReadOnlyList<OutboundMessage>>(0);
                lock (gate)
                {
                    delivered.AddRange(messages);
                }

                return Task.FromResult<IReadOnlyList<SendResult>>(
                    messages.Select(static _ => new SendResult(true, 0UL)).ToList());
            });
        bus.StartPublishing();

        // Act — publish a single message; the first send attempt faults, the retry must succeed.
        await bus.PublishAsync(new BusTestMessage("survives-transient-failure"), CancellationToken.None);

        // Assert — poll for delivery. With the bug (loop dies on the first throw) this never completes
        // and the test fails at the deadline; with the retry fix the message arrives after backoff.
        DateTime deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
        while (DateTime.UtcNow < deadline)
        {
            lock (gate)
            {
                if (delivered.Count > 0)
                    break;
            }

            await Task.Delay(20);
        }

        lock (gate)
        {
            delivered.Should().HaveCount(1,
                because: "a single transient send failure must not permanently kill the publisher loop; " +
                         "the batch is retried with backoff and the message is still delivered");
        }

        await bus.DisposeAsync();
    }

    [Fact]
    public async Task PublisherLoop_WhenBatchFailsNonRetryably_DropsItAndKeepsDelivering()
    {
        // Arrange — the adapter throws a deterministic, non-retryable exception for any batch that
        // contains a "poison" message; healthy batches succeed.
        var delivered = new List<OutboundMessage>();
        var gate = new object();

        var (bus, adapter, _) = CreateBus(publisherRetryInitialDelay: TimeSpan.FromMilliseconds(20));
        adapter.SendBatchAsync(
                Arg.Any<IReadOnlyList<OutboundMessage>>(),
                Arg.Any<CancellationToken>())
            .Returns(callInfo =>
            {
                var messages = callInfo.ArgAt<IReadOnlyList<OutboundMessage>>(0);
                if (messages.Any(m => m.Headers.ContainsKey("x-poison")))
                {
                    throw new BareWireConfigurationException(
                        optionName: "x-poison",
                        optionValue: "bad",
                        expectedValue: "a deterministic configuration error that can never succeed on retry");
                }

                lock (gate)
                {
                    delivered.AddRange(messages);
                }

                return Task.FromResult<IReadOnlyList<SendResult>>(
                    messages.Select(static _ => new SendResult(true, 0UL)).ToList());
            });
        bus.StartPublishing();

        // Act — publish a poison message first; give the loop time to pick it up and drop it,
        // then publish a healthy message as a separate batch.
        await bus.PublishAsync(new BusTestMessage("poison"),
            new Dictionary<string, string> { ["x-poison"] = "1" }, CancellationToken.None);
        await Task.Delay(100);
        await bus.PublishAsync(new BusTestMessage("good"), CancellationToken.None);

        // Assert — with the bug (retry every exception forever) the loop wedges on the poison batch
        // and "good" never arrives; with the fix the poison batch is dropped and the loop advances.
        await WaitForDeliveryAsync(delivered, gate);

        lock (gate)
        {
            delivered.Should().HaveCount(1,
                because: "a non-retryable batch must be dropped so the publisher loop keeps delivering");
            delivered.Should().NotContain(m => m.Headers.ContainsKey("x-poison"),
                "the poison batch must not be delivered");
        }

        await bus.DisposeAsync();
    }

    [Fact]
    public async Task DisposeAsync_WhenTransportWaitsForever_ReturnsWithinTheDrainDeadline()
    {
        // Arrange — the transport waits on broker flow control for as long as the token allows (a blocked
        // RabbitMQ publish connection), both in the loop and in the shutdown drain.
        var (bus, adapter, _) = CreateBus(shutdownDrainTimeout: TimeSpan.FromMilliseconds(200));
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        adapter.SendBatchAsync(
                Arg.Any<IReadOnlyList<OutboundMessage>>(),
                Arg.Any<CancellationToken>())
            .Returns(async callInfo =>
            {
                entered.TrySetResult();
                await Task.Delay(Timeout.Infinite, callInfo.ArgAt<CancellationToken>(1));
                return (IReadOnlyList<SendResult>)[];
            });
        bus.StartPublishing();
        await bus.PublishAsync(new BusTestMessage("stuck"), CancellationToken.None);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // Act
        Func<Task> dispose = async () => await bus.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));

        // Assert
        await dispose.Should().NotThrowAsync();
    }

    [Fact]
    public async Task PublisherLoop_WhenSendFailsPersistently_StopsRetryingAndAdvances()
    {
        // Arrange — the adapter throws a transport exception that NEVER recovers for poison batches
        // (e.g. a missing SQS MessageGroupId / Pub-Sub ordering key). Bounded retries must give up.
        var delivered = new List<OutboundMessage>();
        var gate = new object();

        var (bus, adapter, _) = CreateBus(
            publisherRetryInitialDelay: TimeSpan.FromMilliseconds(5),
            publisherMaxSendAttempts: 3);
        adapter.SendBatchAsync(
                Arg.Any<IReadOnlyList<OutboundMessage>>(),
                Arg.Any<CancellationToken>())
            .Returns(callInfo =>
            {
                var messages = callInfo.ArgAt<IReadOnlyList<OutboundMessage>>(0);
                if (messages.Any(m => m.Headers.ContainsKey("x-poison")))
                {
                    throw new BareWireTransportException("always fails", "test", endpointAddress: null);
                }

                lock (gate)
                {
                    delivered.AddRange(messages);
                }

                return Task.FromResult<IReadOnlyList<SendResult>>(
                    messages.Select(static _ => new SendResult(true, 0UL)).ToList());
            });
        bus.StartPublishing();

        // Act
        await bus.PublishAsync(new BusTestMessage("poison"),
            new Dictionary<string, string> { ["x-poison"] = "1" }, CancellationToken.None);
        await Task.Delay(150); // allow the 3 bounded attempts to exhaust and the batch to be dropped
        await bus.PublishAsync(new BusTestMessage("good"), CancellationToken.None);

        // Assert — with the bug (unbounded retry) the loop wedges forever; with the fix the bounded
        // retries are exhausted, the batch is dropped, and the loop advances to deliver "good".
        await WaitForDeliveryAsync(delivered, gate);

        lock (gate)
        {
            delivered.Should().HaveCount(1,
                because: "after bounded retries are exhausted the poison batch is dropped and the loop advances");
        }

        await bus.DisposeAsync();
    }

    // Characterizes the direct (fire-and-forget) publish-path contract for guaranteed-routing:
    // when SendBatchAsync returns normally with IsConfirmed:false (the broker accepted but could not
    // route the message — what RabbitMQ guaranteed-routing surfaces), the publisher loop treats the
    // batch as handled and ADVANCES. It does NOT retry such a permanent rejection (a result marked as
    // retryable is covered by BareWireBusUnconfirmedPublishTests) and does NOT surface an
    // error to the PublishAsync caller — the caller never receives a SendResult on this path. The
    // fail-closed behavior of guaranteed routing is realized by SendResult consumers (the outbox
    // dispatcher), not by this fire-and-forget path. Guard: if the loop is ever changed to retry or
    // throw on IsConfirmed:false, this test turns red.
    [Fact]
    public async Task PublisherLoop_WhenSendReturnsUnconfirmed_DoesNotRetryAndAdvances()
    {
        // Arrange — the adapter returns IsConfirmed:false (NO throw) for the "unroutable" batch,
        // exactly as the RabbitMQ adapter does for a mandatory return under guaranteed routing.
        var delivered = new List<OutboundMessage>();
        var gate = new object();

        var (bus, adapter, _) = CreateBus(
            publisherRetryInitialDelay: TimeSpan.FromMilliseconds(5),
            publisherMaxSendAttempts: 3);
        adapter.SendBatchAsync(
                Arg.Any<IReadOnlyList<OutboundMessage>>(),
                Arg.Any<CancellationToken>())
            .Returns(callInfo =>
            {
                var messages = callInfo.ArgAt<IReadOnlyList<OutboundMessage>>(0);

                // Per-message result so the test is robust to how the loop batches: an "x-unroutable"
                // message gets a non-throwing negative confirm (what the RabbitMQ adapter returns for a
                // mandatory return); every other message is delivered normally — even if both land in
                // the same batch.
                var results = new List<SendResult>(messages.Count);
                foreach (OutboundMessage m in messages)
                {
                    if (m.Headers.ContainsKey("x-unroutable"))
                    {
                        results.Add(new SendResult(false, 0UL));
                    }
                    else
                    {
                        lock (gate)
                        {
                            delivered.Add(m);
                        }

                        results.Add(new SendResult(true, 0UL));
                    }
                }

                return Task.FromResult<IReadOnlyList<SendResult>>(results);
            });
        bus.StartPublishing();

        // Act — publish an unroutable message (negative confirm), then a routable one.
        Func<Task> publishUnroutable = async () => await bus.PublishAsync(
            new BusTestMessage("unroutable"),
            new Dictionary<string, string> { ["x-unroutable"] = "1" },
            CancellationToken.None);
        await publishUnroutable.Should().NotThrowAsync(
            "the direct fire-and-forget path never surfaces a SendResult or error to the caller");

        await Task.Delay(150); // window in which a retry-on-negative-confirm loop would re-send the batch
        await bus.PublishAsync(new BusTestMessage("good"), CancellationToken.None);

        // Assert — the loop advanced and delivered the routable message (it did not wedge on the
        // unconfirmed batch).
        await WaitForDeliveryAsync(delivered, gate);

        lock (gate)
        {
            delivered.Should().HaveCount(1,
                because: "a negative confirm is treated as handled; the loop advances to the next message");
        }

        // Assert — the unconfirmed batch was sent exactly once: the fire-and-forget path does NOT
        // retry on IsConfirmed:false (it ignores SendResult for redelivery).
        await adapter.Received(1).SendBatchAsync(
            Arg.Is<IReadOnlyList<OutboundMessage>>(msgs => msgs.Any(m => m.Headers.ContainsKey("x-unroutable"))),
            Arg.Any<CancellationToken>());

        await bus.DisposeAsync();
    }

    private static async Task WaitForDeliveryAsync(
        List<OutboundMessage> delivered, object gate, int expected = 1, int timeoutMs = 5000)
    {
        DateTime deadline = DateTime.UtcNow + TimeSpan.FromMilliseconds(timeoutMs);
        while (DateTime.UtcNow < deadline)
        {
            lock (gate)
            {
                if (delivered.Count >= expected)
                    return;
            }

            await Task.Delay(20);
        }
    }

    // ── PublishRawAsync ───────────────────────────────────────────────────────

    [Fact]
    public async Task PublishRawAsync_SendsViaAdapter()
    {
        var (bus, adapter, _) = CreateBus();
        bus.StartPublishing();

        byte[] payload = [1, 2, 3];
        await bus.PublishRawAsync(payload, "application/octet-stream", CancellationToken.None);

        // Wait for the publish pump to flush.
        await WaitUntilAsync(() => adapter.ReceivedCalls().Any(
            static c => c.GetMethodInfo().Name == nameof(ITransportAdapter.SendBatchAsync)));

        await adapter.Received(1).SendBatchAsync(
            Arg.Is<IReadOnlyList<OutboundMessage>>(msgs =>
                msgs.Count == 1 &&
                msgs[0].ContentType == "application/octet-stream"),
            Arg.Any<CancellationToken>());

        await bus.DisposeAsync();
    }

    // ── GetSendEndpoint ───────────────────────────────────────────────────────

    [Fact]
    public async Task GetSendEndpoint_ReturnsSameInstanceForSameUri()
    {
        var (bus, _, _) = CreateBus();
        Uri address = new("rabbitmq://localhost/my-queue");

        ISendEndpoint first = await bus.GetSendEndpoint(address, CancellationToken.None);
        ISendEndpoint second = await bus.GetSendEndpoint(address, CancellationToken.None);

        first.Should().BeSameAs(second);

        await bus.DisposeAsync();
    }

    [Fact]
    public async Task GetSendEndpoint_CachesPerUri()
    {
        var (bus, _, _) = CreateBus();
        Uri addressA = new("rabbitmq://localhost/queue-a");
        Uri addressB = new("rabbitmq://localhost/queue-b");

        ISendEndpoint endpointA = await bus.GetSendEndpoint(addressA, CancellationToken.None);
        ISendEndpoint endpointB = await bus.GetSendEndpoint(addressB, CancellationToken.None);

        endpointA.Should().NotBeSameAs(endpointB);
        endpointA.Address.Should().Be(addressA);
        endpointB.Address.Should().Be(addressB);

        await bus.DisposeAsync();
    }

    [Fact]
    public async Task GetSendEndpoint_WithCorrelationIdQuery_DoesNotCacheEndpoint()
    {
        var (bus, _, _) = CreateBus();
        Uri cachedAddress = new("rabbitmq://localhost/reply-q");

        for (int i = 0; i < 50; i++)
        {
            // The two reply shapes of ConsumeContext.RespondAsync: a ReplyTo queue with its own
            // correlation-id query, and a sender-chosen reply queue without a query (ReplyTo without
            // a correlation-id, or the MassTransit responseAddress).
            Uri replyAddress = new($"queue://localhost/reply-q?correlation-id={Guid.NewGuid():D}");
            Uri senderChosenQueue = new($"queue://localhost/reply-{i}");

            ISendEndpoint replyEndpoint = await bus.GetSendEndpoint(replyAddress, CancellationToken.None);
            replyEndpoint.Address.Should().Be(replyAddress);

            ISendEndpoint queueEndpoint = await bus.GetSendEndpoint(senderChosenQueue, CancellationToken.None);
            queueEndpoint.Address.Should().Be(senderChosenQueue);

            await bus.GetSendEndpoint(cachedAddress, CancellationToken.None);
        }

        // Only the rabbitmq:// address without a query is cached, once.
        SendEndpointCacheCount(bus).Should().Be(1);

        await bus.DisposeAsync();
    }

    // ── SendAsync via queue: scheme ───────────────────────────────────────────

    [Fact]
    public async Task SendAsync_WithQueueSchemeUri_SetsBwExchangeToEmpty()
    {
        // Arrange — capture messages sent to the adapter.
        var (bus, adapter, _) = CreateBus();
        BatchCapture capture = BatchCapture.Attach(adapter);
        bus.StartPublishing();

        Uri queueUri = new("queue://localhost/amq.gen-reply-queue");
        ISendEndpoint endpoint = await bus.GetSendEndpoint(queueUri, CancellationToken.None);

        // Act
        await endpoint.SendAsync(new BusTestMessage("response"), CancellationToken.None);

        var capturedBatches = await capture.WaitForBatchesAsync();

        // Assert — the outbound message must carry BW-Exchange="" to trigger default-exchange delivery.
        capturedBatches.Should().HaveCount(1);
        OutboundMessage sent = capturedBatches[0][0];
        sent.Headers.Should().ContainKey("BW-Exchange");
        sent.Headers["BW-Exchange"].Should().BeEmpty();

        await bus.DisposeAsync();
    }

    [Fact]
    public async Task SendAsync_WithQueueSchemeUriAndCorrelationId_ExtractsCorrelationIdFromQuery()
    {
        // Arrange
        var (bus, adapter, _) = CreateBus();
        BatchCapture capture = BatchCapture.Attach(adapter);
        bus.StartPublishing();

        string corrId = "f47ac10b-58cc-4372-a567-0e02b2c3d479";
        Uri queueUri = new($"queue://localhost/reply-queue?correlation-id={Uri.EscapeDataString(corrId)}");
        ISendEndpoint endpoint = await bus.GetSendEndpoint(queueUri, CancellationToken.None);

        // Act
        await endpoint.SendAsync(new BusTestMessage("response"), CancellationToken.None);
        var capturedBatches = await capture.WaitForBatchesAsync();

        // Assert — correlation-id must be present in the outbound headers.
        capturedBatches.Should().HaveCount(1);
        OutboundMessage sent = capturedBatches[0][0];
        sent.Headers.Should().ContainKey("correlation-id");
        sent.Headers["correlation-id"].Should().Be(corrId);
        sent.Headers["BW-Exchange"].Should().BeEmpty();

        await bus.DisposeAsync();
    }

    // ── SendAsync via exchange: scheme ────────────────────────────────────────

    [Fact]
    public async Task SendAsync_WithExchangeScheme_SetsExchangeHeaderAndClearsRoutingKey()
    {
        // Arrange — capture messages sent to the adapter.
        var (bus, adapter, _) = CreateBus();
        BatchCapture capture = BatchCapture.Attach(adapter);
        bus.StartPublishing();

        Uri exchangeUri = new("exchange:my-exchange");
        ISendEndpoint endpoint = await bus.GetSendEndpoint(exchangeUri, CancellationToken.None);

        // Act
        await endpoint.SendAsync(new BusTestMessage("event"), CancellationToken.None);

        var capturedBatches = await capture.WaitForBatchesAsync();

        // Assert — BW-Exchange must be set to the exchange name and RoutingKey must be empty.
        capturedBatches.Should().HaveCount(1);
        OutboundMessage sent = capturedBatches[0][0];
        sent.Headers.Should().ContainKey("BW-Exchange");
        sent.Headers["BW-Exchange"].Should().Be("my-exchange");
        sent.RoutingKey.Should().BeEmpty();

        await bus.DisposeAsync();
    }

    [Fact]
    public async Task SendAsync_WithNonQueueSchemeUri_DoesNotSetBwExchange()
    {
        // Arrange
        var (bus, adapter, _) = CreateBus();
        BatchCapture capture = BatchCapture.Attach(adapter);
        bus.StartPublishing();

        Uri regularUri = new("rabbitmq://localhost/some-queue");
        ISendEndpoint endpoint = await bus.GetSendEndpoint(regularUri, CancellationToken.None);

        // Act
        await endpoint.SendAsync(new BusTestMessage("direct"), CancellationToken.None);
        var capturedBatches = await capture.WaitForBatchesAsync();

        // Assert — BW-Exchange header must not be present for a non-queue: URI.
        capturedBatches.Should().HaveCount(1);
        OutboundMessage sent = capturedBatches[0][0];
        sent.Headers.Should().NotContainKey("BW-Exchange");

        await bus.DisposeAsync();
    }

    // ── PublishAsync with custom headers ─────────────────────────────────────

    [Fact]
    public async Task PublishAsync_WithCustomHeaders_MergesHeaders()
    {
        // Arrange — capture outbound messages.
        var (bus, adapter, _) = CreateBus();
        BatchCapture capture = BatchCapture.Attach(adapter);
        bus.StartPublishing();

        var customHeaders = new Dictionary<string, string>
        {
            ["x-custom-header"] = "custom-value",
            ["x-tenant-id"] = "tenant-42",
        };

        // Act
        await bus.PublishAsync(new BusTestMessage("hello"), customHeaders, CancellationToken.None);
        var capturedBatches = await capture.WaitForBatchesAsync();

        // Assert — custom headers must be present alongside framework headers.
        capturedBatches.Should().HaveCount(1);
        OutboundMessage sent = capturedBatches[0][0];
        sent.Headers.Should().ContainKey("x-custom-header");
        sent.Headers["x-custom-header"].Should().Be("custom-value");
        sent.Headers.Should().ContainKey("x-tenant-id");
        sent.Headers["x-tenant-id"].Should().Be("tenant-42");

        // Framework headers must also be present.
        sent.Headers.Should().ContainKey("BW-MessageType");
        sent.Headers.Should().ContainKey("message-id");

        await bus.DisposeAsync();
    }

    [Fact]
    public async Task PublishAsync_WithMessageIdHeader_UsesProvidedMessageId()
    {
        // Arrange — capture outbound messages.
        var (bus, adapter, _) = CreateBus();
        BatchCapture capture = BatchCapture.Attach(adapter);
        bus.StartPublishing();

        Guid originalMessageId = new("a1b2c3d4-e5f6-7890-abcd-ef1234567890");
        var headers = new Dictionary<string, string>
        {
            ["message-id"] = originalMessageId.ToString(),
        };

        // Act
        await bus.PublishAsync(new BusTestMessage("redeliver"), headers, CancellationToken.None);
        var capturedBatches = await capture.WaitForBatchesAsync();

        // Assert — the outbound message-id must equal the caller-supplied value, not a new Guid.
        capturedBatches.Should().HaveCount(1);
        OutboundMessage sent = capturedBatches[0][0];
        sent.Headers.Should().ContainKey("message-id");
        sent.Headers["message-id"].Should().Be(originalMessageId.ToString());

        await bus.DisposeAsync();
    }

    // ── DisposeAsync ──────────────────────────────────────────────────────────

    [Fact]
    public async Task DisposeAsync_DrainsOutgoingChannel()
    {
        var (bus, adapter, _) = CreateBus();
        bus.StartPublishing();

        // Enqueue several messages then dispose — they should be flushed before shutdown.
        for (int i = 0; i < 5; i++)
            await bus.PublishAsync(new BusTestMessage($"msg-{i}"), CancellationToken.None);

        await bus.DisposeAsync();

        // The adapter must have received at least one batch covering all 5 messages.
        await adapter.Received().SendBatchAsync(
            Arg.Any<IReadOnlyList<OutboundMessage>>(),
            Arg.Any<CancellationToken>());
    }

    // ── PublishAsync with IRoutingKeyResolver ─────────────────────────────────

    [Fact]
    public async Task PublishAsync_WithRoutingKeyMapping_UsesResolvedKey()
    {
        // Arrange — capture outbound messages.

        IRoutingKeyResolver resolver = Substitute.For<IRoutingKeyResolver>();
        resolver.Resolve<BusTestMessage>().Returns("order.created");

        var (bus, adapter, _) = CreateBus(routingKeyResolver: resolver);
        BatchCapture capture = BatchCapture.Attach(adapter);
        bus.StartPublishing();

        // Act
        await bus.PublishAsync(new BusTestMessage("hello"), CancellationToken.None);
        var capturedBatches = await capture.WaitForBatchesAsync();

        // Assert — the outbound message must carry the mapped routing key.
        capturedBatches.Should().HaveCount(1);
        OutboundMessage sent = capturedBatches[0][0];
        sent.RoutingKey.Should().Be("order.created");

        await bus.DisposeAsync();
    }

    // Guards the wait semantics of BatchCapture.WaitForBatchesAsync (not the production publish path):
    // a transport send slower than the former fixed 50 ms wait must still be observed.
    [Fact]
    public async Task PublishAsync_WhenTransportSendIsSlow_CaptureObservesBatchAfterPumpCompletes()
    {
        // Arrange — the adapter acknowledges only after 200 ms, well beyond a fixed 50 ms wait.
        IRoutingKeyResolver resolver = Substitute.For<IRoutingKeyResolver>();
        resolver.Resolve<BusTestMessage>().Returns("order.created");
        var (bus, adapter, _) = CreateBus(routingKeyResolver: resolver);
        BatchCapture capture = BatchCapture.Attach(adapter, sendDelay: TimeSpan.FromMilliseconds(200));
        bus.StartPublishing();

        // Act
        await bus.PublishAsync(new BusTestMessage("slow"), CancellationToken.None);
        var batches = await capture.WaitForBatchesAsync();

        // Assert
        batches.Should().HaveCount(1);
        batches[0][0].RoutingKey.Should().Be("order.created");

        await bus.DisposeAsync();
    }

    // ── SendRawAsync via queue: scheme ────────────────────────────────────────
    // These tests cover the B3 bug fix: SendRawAsync must apply the BW-Exchange=""
    // header for queue:// URIs so the transport adapter routes via the default AMQP
    // exchange instead of raising BareWireConfigurationException.

    [Fact]
    public async Task SendRawAsync_WithQueueSchemeUri_SetsBwExchangeToEmpty()
    {
        // Arrange — capture messages sent to the adapter.
        var (bus, adapter, _) = CreateBus();
        BatchCapture capture = BatchCapture.Attach(adapter);
        bus.StartPublishing();

        Uri queueUri = new("queue://localhost/amq.gen-reply-queue");
        ISendEndpoint endpoint = await bus.GetSendEndpoint(queueUri, CancellationToken.None);

        byte[] payload = [1, 2, 3];

        // Act
        await endpoint.SendRawAsync(payload, "application/vnd.masstransit+json", CancellationToken.None);
        var capturedBatches = await capture.WaitForBatchesAsync();

        // Assert — the outbound message must carry BW-Exchange="" to trigger default-exchange delivery.
        capturedBatches.Should().HaveCount(1);
        OutboundMessage sent = capturedBatches[0][0];
        sent.Headers.Should().ContainKey("BW-Exchange",
            because: "SendRawAsync with queue:// URI must set BW-Exchange=\"\" so the transport routes " +
                     "via the AMQP default exchange (not DefaultExchange which may be empty)");
        sent.Headers["BW-Exchange"].Should().BeEmpty();
        sent.RoutingKey.Should().Be("amq.gen-reply-queue");
        sent.ContentType.Should().Be("application/vnd.masstransit+json");

        await bus.DisposeAsync();
    }

    [Fact]
    public async Task SendRawAsync_WithExchangeSchemeUri_SetsExchangeHeaderAndClearsRoutingKey()
    {
        // Arrange
        var (bus, adapter, _) = CreateBus();
        BatchCapture capture = BatchCapture.Attach(adapter);
        bus.StartPublishing();

        Uri exchangeUri = new("exchange:my-fanout");
        ISendEndpoint endpoint = await bus.GetSendEndpoint(exchangeUri, CancellationToken.None);

        byte[] payload = [10, 20, 30];

        // Act
        await endpoint.SendRawAsync(payload, "application/json", CancellationToken.None);
        var capturedBatches = await capture.WaitForBatchesAsync();

        // Assert — BW-Exchange must be the exchange name and RoutingKey must be empty.
        capturedBatches.Should().HaveCount(1);
        OutboundMessage sent = capturedBatches[0][0];
        sent.Headers.Should().ContainKey("BW-Exchange");
        sent.Headers["BW-Exchange"].Should().Be("my-fanout");
        sent.RoutingKey.Should().BeEmpty();
        sent.ContentType.Should().Be("application/json");

        await bus.DisposeAsync();
    }
}
