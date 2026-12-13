using System.Buffers;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Threading.Channels;
using AwesomeAssertions;
using BareWire.Abstractions;
using BareWire.Abstractions.Configuration;
using BareWire.Abstractions.Observability;
using BareWire.Abstractions.Pipeline;
using BareWire.Abstractions.Serialization;
using BareWire.Abstractions.Topology;
using BareWire.Abstractions.Transport;
using BareWire.Bus;
using BareWire.Configuration;
using BareWire.FlowControl;
using BareWire.Pipeline;
using BareWire.Serialization;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace BareWire.UnitTests.Core.Bus;

/// <summary>
/// Unit tests for <see cref="BusShutdownOptions"/> and for the graceful-drain coordination that
/// <see cref="BareWireBusControl.StopAsync"/> performs before cancelling consumer loops, when the
/// transport adapter implements the internal <see cref="IGracefulDrainTransport"/> seam.
/// </summary>
public sealed class BareWireBusControlGracefulDrainTests
{
    private const string EndpointName = "drain-queue";

    private sealed record DrainProbe(int Value);
    private sealed record FollowUp(int Value);
    private sealed record FourByteProbe(int Value);

    private sealed class DrainProbeConsumer : IConsumer<DrainProbe>
    {
        public Task ConsumeAsync(ConsumeContext<DrainProbe> context) => Task.CompletedTask;
    }

    /// <summary>
    /// Bundles the control under test with the test doubles a graceful-drain scenario needs to
    /// observe: the transport adapter, the events log (drain / consumer-cancellation ordering),
    /// and the consumer loop's own cancellation token (captured from the first
    /// <see cref="ITransportAdapter.ConsumeAsync"/> call).
    /// </summary>
    private sealed class Harness
    {
        internal BareWireBusControl Control { get; set; } = null!;
        internal ITransportAdapter Adapter { get; set; } = null!;
        internal ConcurrentQueue<string> Events { get; } = new();
        internal TaskCompletionSource<CancellationToken> ConsumerTokenReady { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    // Never actually reaches a message — the consume stream blocks until the runner's token is
    // cancelled, at which point it records "consumers-cancelled" so tests can assert ordering.
    private static async IAsyncEnumerable<InboundMessage> ConsumeForeverAsync(
        Harness harness, [EnumeratorCancellation] CancellationToken consumerToken)
    {
        harness.ConsumerTokenReady.TrySetResult(consumerToken);

        try
        {
            await Task.Delay(Timeout.Infinite, consumerToken).ConfigureAwait(false);
        }
        finally
        {
            harness.Events.Enqueue("consumers-cancelled");
        }

        yield break;
    }

    private static Harness CreateControl(
        BusShutdownOptions? shutdownOptions,
        bool withDrainSeam = true,
        ITransportAdapter? transport = null,
        PublishFlowControlOptions? publishFlowControl = null,
        IBareWireInstrumentation? instrumentation = null)
    {
        ITransportAdapter adapter = withDrainSeam
            ? Substitute.For<ITransportAdapter, IGracefulDrainTransport>()
            : Substitute.For<ITransportAdapter>();

        adapter.TransportName.Returns("test");
        adapter.DeployTopologyAsync(Arg.Any<TopologyDeclaration>(), Arg.Any<CancellationToken>())
               .Returns(Task.CompletedTask);
        adapter.SendBatchAsync(Arg.Any<IReadOnlyList<OutboundMessage>>(), Arg.Any<CancellationToken>())
               .Returns(callInfo =>
               {
                   var messages = callInfo.ArgAt<IReadOnlyList<OutboundMessage>>(0);
                   return Task.FromResult<IReadOnlyList<SendResult>>(
                       messages.Select(static _ => new SendResult(true, 0UL)).ToList());
               });

        Harness harness = new() { Adapter = adapter };

        adapter.ConsumeAsync(Arg.Any<string>(), Arg.Any<FlowControlOptions>(), Arg.Any<CancellationToken>())
               .Returns(callInfo => ConsumeForeverAsync(harness, callInfo.ArgAt<CancellationToken>(2)));

        IMessageSerializer serializer = Substitute.For<IMessageSerializer>();
        serializer.ContentType.Returns("application/json");
        serializer.When(s => s.Serialize(Arg.Any<object>(), Arg.Any<IBufferWriter<byte>>())).Do(_ => { });
        serializer.When(s => s.Serialize(Arg.Any<FourByteProbe>(), Arg.Any<IBufferWriter<byte>>()))
                  .Do(ci => ci.ArgAt<IBufferWriter<byte>>(1)
                      .Write(BitConverter.GetBytes(ci.ArgAt<FourByteProbe>(0).Value)));

        IDeserializerResolver deserializerResolver = Substitute.For<IDeserializerResolver>();

        IServiceScopeFactory scopeFactory = Substitute.For<IServiceScopeFactory>();
        IServiceScope scope = Substitute.For<IServiceScope>();
        IServiceProvider provider = Substitute.For<IServiceProvider>();
        scopeFactory.CreateScope().Returns(scope);
        scope.ServiceProvider.Returns(provider);
        provider.GetService(typeof(IEnumerable<IMessageMiddleware>)).Returns(Array.Empty<IMessageMiddleware>());

        MiddlewareChain chain = new([]);
        MessagePipeline pipeline = new(chain, deserializerResolver, NullLogger<MessagePipeline>.Instance, new NullInstrumentation());
        FlowController flowController = new(NullLogger<FlowController>.Instance);

        BareWireBus bus = new(
            transport ?? adapter,
            new DefaultSerializerResolver(serializer),
            pipeline,
            flowController,
            publishFlowControl ?? new PublishFlowControlOptions(),
            NullLogger<BareWireBus>.Instance,
            instrumentation ?? new NullInstrumentation());

        BusConfigurator configurator = new();
        configurator.HasInMemoryTransport = true;

        EndpointBinding binding = new()
        {
            EndpointName = EndpointName,
            PrefetchCount = 4,
            Consumers = [new ConsumerRegistration(typeof(DrainProbeConsumer), typeof(DrainProbe))],
        };

        BareWireBusControl control = new(
            bus,
            transport ?? adapter,
            flowController,
            configurator,
            NullLogger<BareWireBusControl>.Instance,
            topology: null,
            endpointBindings: [binding],
            deserializerResolver: deserializerResolver,
            scopeFactory: scopeFactory,
            instrumentation: new NullInstrumentation(),
            loggerFactory: NullLoggerFactory.Instance,
            sagaDispatchers: [],
            shutdownOptions: shutdownOptions);

        harness.Control = control;
        return harness;
    }

    // ── BusShutdownOptions ────────────────────────────────────────────────────

    [Fact]
    public void BusShutdownOptions_Default_DrainTimeoutIsTenSeconds()
        => new BusShutdownOptions().DrainTimeout.Should().Be(TimeSpan.FromSeconds(10));

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void BusShutdownOptions_DrainTimeoutNotPositive_ThrowsArgumentOutOfRange(int ms)
    {
        Action act = () => _ = new BusShutdownOptions { DrainTimeout = TimeSpan.FromMilliseconds(ms) };
        act.Should().Throw<ArgumentOutOfRangeException>();
    }

    [Fact]
    public void BusShutdownOptions_DrainTimeoutExceedsTimerBound_ThrowsArgumentOutOfRange()
    {
        Action act = () => _ = new BusShutdownOptions { DrainTimeout = TimeSpan.MaxValue };
        act.Should().Throw<ArgumentOutOfRangeException>();
    }

    // ── StopAsync graceful drain ──────────────────────────────────────────────

    [Fact]
    public async Task StopAsync_WithDrainTransport_DrainsBeforeCancellingConsumersThenDisposesBus()
    {
        Harness h = CreateControl(shutdownOptions: null);
        ((IGracefulDrainTransport)h.Adapter).DrainAsync(Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                h.Events.Enqueue("drain");
                return Task.CompletedTask;
            });

        await h.Control.StartAsync();
        await h.ConsumerTokenReady.Task.WaitAsync(TimeSpan.FromSeconds(5));

        await h.Control.StopAsync().WaitAsync(TimeSpan.FromSeconds(5));

        h.Events.Should().ContainInOrder("drain", "consumers-cancelled");

        Func<Task> publish = () => h.Control.PublishAsync(new DrainProbe(1));
        await publish.Should().ThrowAsync<ObjectDisposedException>();
    }

    [Fact]
    public async Task StopAsync_FollowUpEventStillInPublishChannelAfterAck_IsConsumedBeforeConsumersAreCancelled()
    {
        Harness h = CreateControl(shutdownOptions: null);

        int inFlight = 1; // a message is currently "being handled" when the drain starts
        int handlerStarted = 0;
        bool followUpConsumed = false;
        bool consumerTokenCancelledWhenFollowUpConsumed = true; // poisoned — must be overwritten below

        ((IGracefulDrainTransport)h.Adapter).DrainAsync(Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>())
            .Returns(async callInfo =>
            {
                CancellationToken token = callInfo.ArgAt<CancellationToken>(1);

                if (Interlocked.Exchange(ref handlerStarted, 1) == 0)
                {
                    // Simulated in-flight handler: publishes a follow-up event, then Acks.
                    _ = Task.Run(async () =>
                    {
                        await h.Control.PublishAsync(new FollowUp(1));
                        Interlocked.Decrement(ref inFlight);
                    });
                }

                while (Volatile.Read(ref inFlight) != 0)
                {
                    token.ThrowIfCancellationRequested();
                    await Task.Delay(1, CancellationToken.None).ConfigureAwait(false);
                }
            });

        h.Adapter.SendBatchAsync(Arg.Any<IReadOnlyList<OutboundMessage>>(), Arg.Any<CancellationToken>())
            .Returns(async callInfo =>
            {
                var messages = callInfo.ArgAt<IReadOnlyList<OutboundMessage>>(0);

                // Wait until the original message was Acked before "accepting" the follow-up.
                while (Volatile.Read(ref inFlight) != 0)
                    await Task.Delay(1, CancellationToken.None).ConfigureAwait(false);

                Interlocked.Increment(ref inFlight);

                _ = Task.Run(async () =>
                {
                    // Simulates processing time of the next message inside the SendBatchAsync mock;
                    // it does not precede an assertion.
                    await Task.Delay(50).ConfigureAwait(false);
                    CancellationToken consumerToken = await h.ConsumerTokenReady.Task.ConfigureAwait(false);
                    consumerTokenCancelledWhenFollowUpConsumed = consumerToken.IsCancellationRequested;
                    followUpConsumed = true;
                    Interlocked.Decrement(ref inFlight);
                });

                return (IReadOnlyList<SendResult>)messages.Select(static _ => new SendResult(true, 0UL)).ToList();
            });

        await h.Control.StartAsync();
        await h.ConsumerTokenReady.Task.WaitAsync(TimeSpan.FromSeconds(5));

        await h.Control.StopAsync().WaitAsync(TimeSpan.FromSeconds(5));

        followUpConsumed.Should().BeTrue();
        consumerTokenCancelledWhenFollowUpConsumed.Should().BeFalse();
    }

    [Fact]
    public async Task StopAsync_WhenMessageAcceptedByTransportBetweenChecks_WaitsForItBeforeCancellingConsumers()
    {
        Harness h = CreateControl(shutdownOptions: null);

        int inFlight = 0;
        int handlerStarted = 0;
        bool followUpConsumed = false;
        bool consumerTokenCancelledWhenFollowUpConsumed = true; // poisoned — must be overwritten below
        TaskCompletionSource followUpAccepted = new(TaskCreationOptions.RunContinuationsAsynchronously);

        ((IGracefulDrainTransport)h.Adapter).DrainAsync(Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>())
            .Returns(async callInfo =>
            {
                TimeSpan timeout = callInfo.ArgAt<TimeSpan>(0);
                CancellationToken token = callInfo.ArgAt<CancellationToken>(1);

                if (Interlocked.Exchange(ref handlerStarted, 1) == 0)
                {
                    // First call: the transport's own counters are already at zero, but a follow-up
                    // message is published and fully accepted by the transport before this call
                    // returns. The settle delay afterwards lets the publish loop go idle again, so
                    // the outer check right after this call sees it as idle — exactly as if the
                    // acceptance had raced the snapshot taken there.
                    _ = Task.Run(() => h.Control.PublishAsync(new FollowUp(1)));
                    await followUpAccepted.Task.ConfigureAwait(false);
                    await Task.Delay(50, CancellationToken.None).ConfigureAwait(false);
                    return;
                }

                // Every later call honours the real drain contract: poll for the accepted message to
                // clear, the timeout argument to elapse, or the token to be cancelled.
                Stopwatch watch = Stopwatch.StartNew();
                while (Volatile.Read(ref inFlight) != 0)
                {
                    token.ThrowIfCancellationRequested();
                    if (watch.Elapsed >= timeout)
                        return;

                    await Task.Delay(1, CancellationToken.None).ConfigureAwait(false);
                }
            });

        h.Adapter.SendBatchAsync(Arg.Any<IReadOnlyList<OutboundMessage>>(), Arg.Any<CancellationToken>())
            .Returns(callInfo =>
            {
                var messages = callInfo.ArgAt<IReadOnlyList<OutboundMessage>>(0);

                Interlocked.Increment(ref inFlight);
                followUpAccepted.TrySetResult();

                _ = Task.Run(async () =>
                {
                    await Task.Delay(150).ConfigureAwait(false);
                    CancellationToken consumerToken = await h.ConsumerTokenReady.Task.ConfigureAwait(false);
                    consumerTokenCancelledWhenFollowUpConsumed = consumerToken.IsCancellationRequested;
                    followUpConsumed = true;
                    Interlocked.Decrement(ref inFlight);
                });

                return Task.FromResult<IReadOnlyList<SendResult>>(
                    messages.Select(static _ => new SendResult(true, 0UL)).ToList());
            });

        await h.Control.StartAsync();
        await h.ConsumerTokenReady.Task.WaitAsync(TimeSpan.FromSeconds(5));

        await h.Control.StopAsync().WaitAsync(TimeSpan.FromSeconds(5));

        followUpConsumed.Should().BeTrue();
        consumerTokenCancelledWhenFollowUpConsumed.Should().BeFalse();
    }

    [Fact]
    public async Task StopAsync_WithBatchInFlightInPublishLoop_DoesNotCompleteDrainPrematurely()
    {
        Harness h = CreateControl(shutdownOptions: null);
        ((IGracefulDrainTransport)h.Adapter).DrainAsync(Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>())
            .Returns(Task.CompletedTask);

        TaskCompletionSource sendEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource releaseSend = new(TaskCreationOptions.RunContinuationsAsynchronously);
        h.Adapter.SendBatchAsync(Arg.Any<IReadOnlyList<OutboundMessage>>(), Arg.Any<CancellationToken>())
            .Returns(async callInfo =>
            {
                var messages = callInfo.ArgAt<IReadOnlyList<OutboundMessage>>(0);
                sendEntered.TrySetResult();
                await releaseSend.Task.ConfigureAwait(false);
                return (IReadOnlyList<SendResult>)messages.Select(static _ => new SendResult(true, 0UL)).ToList();
            });

        await h.Control.StartAsync();
        await h.ConsumerTokenReady.Task.WaitAsync(TimeSpan.FromSeconds(5));

        await h.Control.PublishAsync(new DrainProbe(1));
        await sendEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Task stop = h.Control.StopAsync();
        await Task.Delay(200);

        stop.IsCompleted.Should().BeFalse();
        CancellationToken consumerToken = await h.ConsumerTokenReady.Task;
        consumerToken.IsCancellationRequested.Should().BeFalse();

        releaseSend.SetResult();

        await stop.WaitAsync(TimeSpan.FromSeconds(5));
        consumerToken.IsCancellationRequested.Should().BeTrue();
    }

    [Fact]
    public async Task StopAsync_WhenDrainNeverCompletes_CancelsConsumersAfterDrainTimeout()
    {
        BusShutdownOptions options = new() { DrainTimeout = TimeSpan.FromMilliseconds(300) };
        Harness h = CreateControl(options);

        List<TimeSpan> receivedTimeouts = [];
        ((IGracefulDrainTransport)h.Adapter).DrainAsync(Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>())
            .Returns(callInfo =>
            {
                lock (receivedTimeouts)
                    receivedTimeouts.Add(callInfo.ArgAt<TimeSpan>(0));

                // Ignores the timeout argument on purpose — the core must still enforce the limit
                // through the cancellation token it passes alongside it.
                return Task.Delay(Timeout.Infinite, callInfo.ArgAt<CancellationToken>(1));
            });

        await h.Control.StartAsync();
        await h.ConsumerTokenReady.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Stopwatch sw = Stopwatch.StartNew();
        await h.Control.StopAsync().WaitAsync(TimeSpan.FromSeconds(5));
        sw.Stop();

        sw.Elapsed.Should().BeGreaterThanOrEqualTo(TimeSpan.FromMilliseconds(250));
        CancellationToken consumerToken = await h.ConsumerTokenReady.Task;
        consumerToken.IsCancellationRequested.Should().BeTrue();
        receivedTimeouts.Should().OnlyContain(t => t <= TimeSpan.FromMilliseconds(300));
    }

    [Fact]
    public async Task StopAsync_WhenDrainIgnoresTimeoutAndToken_CancelsConsumersAfterDrainTimeout()
    {
        BusShutdownOptions options = new() { DrainTimeout = TimeSpan.FromMilliseconds(300) };
        Harness h = CreateControl(options);

        // A non-cooperative adapter: the returned task never completes, whatever timeout or token it is given.
        TaskCompletionSource neverCompletes = new(TaskCreationOptions.RunContinuationsAsynchronously);
        ((IGracefulDrainTransport)h.Adapter).DrainAsync(Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>())
            .Returns(neverCompletes.Task);

        await h.Control.StartAsync();
        await h.ConsumerTokenReady.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Stopwatch sw = Stopwatch.StartNew();
        await h.Control.StopAsync().WaitAsync(TimeSpan.FromSeconds(5));
        sw.Stop();

        sw.Elapsed.Should().BeGreaterThanOrEqualTo(TimeSpan.FromMilliseconds(250));
        CancellationToken consumerToken = await h.ConsumerTokenReady.Task;
        consumerToken.IsCancellationRequested.Should().BeTrue();
    }

    [Fact]
    public async Task StopAsync_WhenHostTokenCancelledDuringDrain_StopsDrainingAndCancelsConsumers()
    {
        BusShutdownOptions options = new() { DrainTimeout = TimeSpan.FromSeconds(30) };
        Harness h = CreateControl(options);

        ((IGracefulDrainTransport)h.Adapter).DrainAsync(Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>())
            .Returns(callInfo => Task.Delay(Timeout.Infinite, callInfo.ArgAt<CancellationToken>(1)));

        await h.Control.StartAsync();
        await h.ConsumerTokenReady.Task.WaitAsync(TimeSpan.FromSeconds(5));

        using CancellationTokenSource host = new(TimeSpan.FromMilliseconds(200));
        await h.Control.StopAsync(host.Token).WaitAsync(TimeSpan.FromSeconds(5));

        CancellationToken consumerToken = await h.ConsumerTokenReady.Task;
        consumerToken.IsCancellationRequested.Should().BeTrue();
    }

    [Fact]
    public async Task StopAsync_WhenDrainThrows_ContinuesShutdown()
    {
        Harness h = CreateControl(shutdownOptions: null);
        ((IGracefulDrainTransport)h.Adapter).DrainAsync(Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>())
            .Returns(_ => throw new InvalidOperationException("transport drain failed"));

        await h.Control.StartAsync();
        await h.ConsumerTokenReady.Task.WaitAsync(TimeSpan.FromSeconds(5));

        await h.Control.StopAsync().WaitAsync(TimeSpan.FromSeconds(5));

        CancellationToken consumerToken = await h.ConsumerTokenReady.Task;
        consumerToken.IsCancellationRequested.Should().BeTrue();
    }

    [Fact]
    public async Task StopAsync_WithoutDrainSeam_CancelsConsumersWithoutWaitingForPublishLoop()
    {
        Harness h = CreateControl(shutdownOptions: null, withDrainSeam: false);

        TaskCompletionSource sendEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        h.Adapter.SendBatchAsync(Arg.Any<IReadOnlyList<OutboundMessage>>(), Arg.Any<CancellationToken>())
            .Returns(async callInfo =>
            {
                var messages = callInfo.ArgAt<IReadOnlyList<OutboundMessage>>(0);
                sendEntered.TrySetResult();

                // Deliberately depends on consumer cancellation — proves the regression: without the
                // drain seam, StopAsync must not wait for publish-loop quiescence before cancelling
                // consumers, or this would deadlock forever.
                CancellationToken consumerToken = await h.ConsumerTokenReady.Task.ConfigureAwait(false);
                while (!consumerToken.IsCancellationRequested)
                    await Task.Delay(5).ConfigureAwait(false);

                return (IReadOnlyList<SendResult>)messages.Select(static _ => new SendResult(true, 0UL)).ToList();
            });

        await h.Control.StartAsync();
        await h.ConsumerTokenReady.Task.WaitAsync(TimeSpan.FromSeconds(5));

        await h.Control.PublishAsync(new DrainProbe(1));
        await sendEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        await h.Control.StopAsync().WaitAsync(TimeSpan.FromSeconds(5));

        CancellationToken consumerTokenFinal = await h.ConsumerTokenReady.Task;
        consumerTokenFinal.IsCancellationRequested.Should().BeTrue();
    }

    // ── StopAsync and publishers waiting for the byte budget ──────────────────

    private static readonly TimeSpan s_limit = TimeSpan.FromSeconds(10);
    private static readonly PublishFlowControlOptions s_oneMessageBudget = new() { MaxPendingBytes = sizeof(int) };

    /// <summary>
    /// Stops one publish between the byte budget and its write: the bus reports pending +1 exactly there.
    /// </summary>
    private sealed class PublishHold : IDisposable
    {
        private readonly ManualResetEventSlim _gate = new();
        private readonly TaskCompletionSource _reached = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _publishes;

        internal PublishHold(int heldPublish)
        {
            Instrumentation = Substitute.For<IBareWireInstrumentation>();
            Instrumentation.StartPublishActivity(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<Guid>())
                .Returns((Activity?)null);
            Instrumentation.When(i => i.RecordPublishPending(Arg.Any<string>(), +1)).Do(_ =>
            {
                if (Interlocked.Increment(ref _publishes) != heldPublish)
                    return;

                _reached.SetResult();
                _gate.Wait(TimeSpan.FromSeconds(60));
            });
        }

        internal IBareWireInstrumentation Instrumentation { get; }

        internal Task Reached => _reached.Task.WaitAsync(s_limit);

        internal void Release() => _gate.Set();

        public void Dispose() => _gate.Set();
    }

    private static async Task PublishFourBytesAsync(
        BareWireBusControl control, string path, int id, CancellationToken cancellationToken = default)
    {
        const string rawType = "application/octet-stream";
        byte[] body = BitConverter.GetBytes(id);
        ISendEndpoint endpoint =
            await control.GetSendEndpoint(new Uri("rabbitmq://localhost/orders"), cancellationToken);
        Task publish = path switch
        {
            "Publish" => control.PublishAsync(new FourByteProbe(id), cancellationToken),
            "PublishRaw" => control.PublishRawAsync(body, rawType, cancellationToken),
            "SendRaw" => endpoint.SendRawAsync(body, rawType, cancellationToken),
            "Send" => endpoint.SendAsync(new FourByteProbe(id), cancellationToken),
            _ => throw new ArgumentOutOfRangeException(nameof(path), path, null),
        };
        await publish;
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
    public async Task StopAsync_PublishersWaitingForTheByteBudget_AreSentBeforeTheBusCloses(
        string path, bool budgetGranted)
    {
        // budgetGranted: false — the publishers still wait for the budget while the publish loop is idle;
        // true — the only one has been granted the budget and has not written its message yet.
        using PublishHold hold = new(heldPublish: budgetGranted ? 2 : 1);
        TaskCompletionSource transportReady = new(TaskCreationOptions.RunContinuationsAsynchronously);
        RecordingTransportAdapter transport = new() { OnSend = _ => transportReady.Task };
        Harness h = CreateControl(shutdownOptions: null, transport: transport, publishFlowControl: s_oneMessageBudget,
            instrumentation: hold.Instrumentation);
        await h.Control.StartAsync();

        // Takes the whole byte budget: held before its write, or held by the transport.
        Task first = Task.Run(() => PublishFourBytesAsync(h.Control, "PublishRaw", 0));
        if (budgetGranted)
            await first.WaitAsync(s_limit);
        else
            await hold.Reached;

        using CancellationTokenSource cts = new();
        List<Task> waiting = [PublishFourBytesAsync(h.Control, path, 1, cts.Token)];
        if (!budgetGranted)
            waiting.Add(PublishFourBytesAsync(h.Control, path, 2));
        waiting.Should().OnlyContain(t => !t.IsCompleted, "the byte budget is exhausted");

        Task stopping = h.Control.StopAsync();
        transportReady.SetResult();
        await hold.Reached;
        await Task.WhenAny(stopping, Task.Delay(300, CancellationToken.None));
        bool stoppedTooEarly = stopping.IsCompleted;

        hold.Release();
        await stopping.WaitAsync(s_limit);
        await Task.WhenAll([first, .. waiting]).ContinueWith(static _ => { }, TaskScheduler.Default).WaitAsync(s_limit);

        stoppedTooEarly.Should().BeFalse("a publisher is still waiting for the byte budget or about to write");
        waiting.Should().OnlyContain(t => t.IsCompletedSuccessfully);
        transport.SentIds.Order().Should().Equal(Enumerable.Range(0, waiting.Count + 1));
    }

    [Fact]
    public async Task StopAsync_MessageLargerThanTheByteBudgetIsWaiting_IsSentAndDoesNotUseUpTheDrainTimeout()
    {
        TaskCompletionSource transportReady = new(TaskCreationOptions.RunContinuationsAsynchronously);
        RecordingTransportAdapter transport = new() { OnSend = _ => transportReady.Task };
        Harness h = CreateControl(new BusShutdownOptions { DrainTimeout = TimeSpan.FromSeconds(60) },
            transport: transport, publishFlowControl: new PublishFlowControlOptions { MaxPendingBytes = 3 });
        await h.Control.StartAsync();
        await PublishFourBytesAsync(h.Control, "PublishRaw", 0).WaitAsync(s_limit); // held by the transport
        Task waiting = PublishFourBytesAsync(h.Control, "PublishRaw", 1);
        waiting.IsCompleted.Should().BeFalse("another message is still pending");

        Task stopping = h.Control.StopAsync();
        transportReady.SetResult();

        await stopping.WaitAsync(s_limit); // far below DrainTimeout
        await waiting.WaitAsync(s_limit);
        transport.SentIds.Should().Equal(0, 1);
    }

    [Fact]
    public async Task StopAsync_PublisherGaveUpOnTheByteBudget_DoesNotWaitForIt()
    {
        TaskCompletionSource transportReady = new(TaskCreationOptions.RunContinuationsAsynchronously);
        RecordingTransportAdapter transport = new() { OnSend = _ => transportReady.Task };
        Harness h = CreateControl(new BusShutdownOptions { DrainTimeout = TimeSpan.FromSeconds(60) },
            transport: transport, publishFlowControl: s_oneMessageBudget);
        await h.Control.StartAsync();
        await PublishFourBytesAsync(h.Control, "PublishRaw", 0); // held by the transport: takes the whole byte budget

        using CancellationTokenSource cts = new();
        Task waiting = PublishFourBytesAsync(h.Control, "PublishRaw", 1, cts.Token);
        waiting.IsCompleted.Should().BeFalse("the byte budget is exhausted");
        await cts.CancelAsync();

        Func<Task> publish = () => waiting.WaitAsync(s_limit);
        await publish.Should().ThrowAsync<OperationCanceledException>();

        Task stopping = h.Control.StopAsync();
        transportReady.TrySetResult();

        await stopping.WaitAsync(s_limit); // far below DrainTimeout
        transport.SentIds.Should().Equal(0);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StopAsync_ByteBudgetIsNeverFreed_StopsAtTheDrainTimeoutOrWhenTheCallerCancels(bool callerCancels)
    {
        TimeSpan stopAfter = TimeSpan.FromMilliseconds(300);
        using PublishHold hold = new(heldPublish: 1);
        Harness h = CreateControl(
            new BusShutdownOptions { DrainTimeout = callerCancels ? TimeSpan.FromSeconds(60) : stopAfter },
            transport: new RecordingTransportAdapter(), publishFlowControl: s_oneMessageBudget,
            instrumentation: hold.Instrumentation);
        await h.Control.StartAsync();
        Task holder = Task.Run(() => PublishFourBytesAsync(h.Control, "PublishRaw", 0));
        await hold.Reached; // keeps the whole byte budget until the end of the test
        Task waiting = PublishFourBytesAsync(h.Control, "PublishRaw", 1);

        using CancellationTokenSource stopToken = new();
        long start = Stopwatch.GetTimestamp();
        if (callerCancels)
            stopToken.CancelAfter(stopAfter);
        await h.Control.StopAsync(stopToken.Token).WaitAsync(s_limit);

        Stopwatch.GetElapsedTime(start).Should()
            .BeGreaterThan(stopAfter * 0.8, "the stop waits for the publisher first");
        Func<Task> publish = () => waiting.WaitAsync(s_limit);
        await publish.Should().ThrowAsync<ChannelClosedException>();
        hold.Release();
        Func<Task> held = () => holder.WaitAsync(s_limit);
        await held.Should().ThrowAsync<ChannelClosedException>();
    }

    [Fact]
    public async Task StopAsync_WithoutDrainTransport_DoesNotWaitForPublishersWaitingForTheByteBudget()
    {
        using PublishHold hold = new(heldPublish: 1);
        Harness h = CreateControl(new BusShutdownOptions { DrainTimeout = TimeSpan.FromSeconds(60) },
            withDrainSeam: false, publishFlowControl: s_oneMessageBudget, instrumentation: hold.Instrumentation);
        await h.Control.StartAsync();
        Task holder = Task.Run(() => PublishFourBytesAsync(h.Control, "PublishRaw", 0));
        await hold.Reached; // keeps the whole byte budget until the end of the test
        Task waiting = PublishFourBytesAsync(h.Control, "PublishRaw", 1);
        waiting.IsCompleted.Should().BeFalse("the byte budget is exhausted");

        await h.Control.StopAsync().WaitAsync(s_limit); // far below DrainTimeout

        Func<Task> publish = () => waiting.WaitAsync(s_limit);
        await publish.Should().ThrowAsync<ChannelClosedException>();
        hold.Release();
        Func<Task> held = () => holder.WaitAsync(s_limit);
        await held.Should().ThrowAsync<ChannelClosedException>();
    }

    /// <summary>Keeps every pool thread busy, so it runs in the non-parallel collection.</summary>
    [Collection(AllocationGateIsolation.Name)]
    public sealed class BusyThreadPoolTests
    {
        // 0 ms: a blocked writer whose wake-up lags behind the loop must still be sent.
        // 20 ms per batch: the blocked writers outlive the stop call, so StopAsync has to wait for them.
        [Theory]
        [InlineData(0)]
        [InlineData(20)]
        public async Task StopAsync_WritersBlockedOnFullChannelAndBusyThreadPool_SendsEveryBlockedWrite(int sendDelayMs)
        {
            const int stops = 10;
            const int writes = 300;
            TimeSpan limit = TimeSpan.FromSeconds(20);

            // Delays every pool work item, so a blocked writer's wake-up lags behind the publisher loop.
            using CancellationTokenSource busy = new();
            Task[] load = [.. Enumerable.Range(0, Environment.ProcessorCount * 8).Select(_ => Task.Run(async () =>
            {
                while (!busy.IsCancellationRequested)
                {
                    Thread.SpinWait(3_000);
                    await Task.Yield();
                }
            }, CancellationToken.None))];

            int failedWrites = 0;
            try
            {
                for (int stop = 0; stop < stops; stop++)
                {
                    TaskCompletionSource firstSend = new(TaskCreationOptions.RunContinuationsAsynchronously);
                    TaskCompletionSource transportReady = new(TaskCreationOptions.RunContinuationsAsynchronously);
                    RecordingTransportAdapter transport = new()
                    {
                        OnSend = async ct =>
                        {
                            firstSend.TrySetResult();
                            await transportReady.Task;
                            await Task.Delay(sendDelayMs, ct);
                        },
                    };
                    Harness h = CreateControl(
                        shutdownOptions: null, transport: transport,
                        publishFlowControl: new PublishFlowControlOptions { MaxPendingPublishes = 1 });
                    await h.Control.StartAsync();
                    Task[] blocked = [.. Enumerable.Range(0, writes).Select(id =>
                        h.Control.PublishRawAsync(BitConverter.GetBytes(id), "application/octet-stream"))];
                    await firstSend.Task.WaitAsync(limit);

                    Task stopping = h.Control.StopAsync();
                    transportReady.SetResult();
                    await stopping.WaitAsync(limit);
                    await Task.WhenAll(blocked).ContinueWith(static _ => { }, TaskScheduler.Default).WaitAsync(limit);

                    int failed = blocked.Count(static t => !t.IsCompletedSuccessfully);
                    transport.SentIds.Should().HaveCount(
                        writes - failed, "a publish succeeds only when its message is sent");
                    failedWrites += failed;
                }
            }
            finally
            {
                await busy.CancelAsync();
                await Task.WhenAll(load);
            }

            failedWrites.Should().Be(0, "a graceful stop waits for the writers that were already blocked");
        }
    }
}
