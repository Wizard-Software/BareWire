#pragma warning disable CA2012 // NSubstitute .Returns()/Received on ValueTask is a known false positive
using System.Buffers;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Reflection;
using System.Text;
using System.Threading.Channels;
using AwesomeAssertions;
using BareWire.Abstractions;
using BareWire.Abstractions.Exceptions;
using BareWire.Abstractions.Transport;
using BareWire.Transport.RabbitMQ;
using BareWire.Transport.RabbitMQ.Internal;
using BareWire.UnitTests.Transport.InMemory;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;
using RabbitMQ.Client.Exceptions;
using Xunit;

namespace BareWire.UnitTests.Transport.RabbitMq;

/// <summary>
/// Guards <c>IDelayedRedeliveryTransport.RedeliverAsync</c> of the RabbitMQ adapter: the copy it publishes, how a
/// broker outcome maps onto the contract (completion, <see cref="DelayedRedeliveryRejectedException"/> or an
/// ambiguous exception), the bounded acquisition of the long-lived confirm channel and its replacement.
/// </summary>
public sealed class RabbitMqTransportAdapterDelayedRedeliveryTests
{
    private const string Endpoint = "orders";
    private const string ChannelIdHeader = "BW-ConsumerChannelId";
    private static readonly TimeSpan Delay = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(5);

    // ── Harness ───────────────────────────────────────────────────────────────

    private sealed record PublishedMessage(
        string Exchange, string RoutingKey, bool Mandatory, BasicProperties Properties, byte[] Body);

    private sealed class Rig : IAsyncDisposable
    {
        private int _factoryCalls;

        internal Rig(
            Func<CancellationToken, int, Task<IChannel>>? factory = null,
            ILogger<RabbitMqTransportAdapter>? logger = null,
            bool registerConsumer = true)
        {
            Time = new FakeTimeProvider();
            Options = new RabbitMqTransportOptions
            {
                ConnectionString = "amqp://guest:guest@rabbit.example:5672/",
                DelayedRedeliveryConfirmTimeout = TimeSpan.FromSeconds(5),
            };
            Adapter = new RabbitMqTransportAdapter(
                Options,
                logger ?? new CapturingLogger<RabbitMqTransportAdapter>(),
                headerMapper: null,
                timeProvider: Time);
            Adapter.CreateConnection = (_, _) => Task.FromException<IConnection>(
                new InvalidOperationException("CreateConnection seam not configured by this test."));
            Adapter.CreateDelayedRedeliveryChannel = ct =>
            {
                int call = Interlocked.Increment(ref _factoryCalls);
                return (factory ?? ((_, _) => Task.FromResult(DefaultChannel())))(ct, call);
            };

            if (registerConsumer)
            {
                RegisterConsumer(Endpoint);
            }
        }

        internal RabbitMqTransportAdapter Adapter { get; }

        internal RabbitMqTransportOptions Options { get; }

        internal FakeTimeProvider Time { get; }

        internal int FactoryCalls => Volatile.Read(ref _factoryCalls);

        internal static IChannel DefaultChannel() => CreateChannel(new Recorder());

        internal void RegisterConsumer(string endpointName, string channelId = "c1")
        {
            var consumer = new RabbitMqConsumer(
                Substitute.For<IChannel>(),
                Channel.CreateBounded<InboundMessage>(1),
                new RabbitMqHeaderMapper(),
                channelId)
            {
                EndpointName = endpointName,
            };
            ((ConcurrentDictionary<string, RabbitMqConsumer>)typeof(RabbitMqTransportAdapter)
                .GetField("_activeConsumers", BindingFlags.NonPublic | BindingFlags.Instance)!
                .GetValue(Adapter)!)[channelId] = consumer;
        }

        public ValueTask DisposeAsync() => Adapter.DisposeAsync();
    }

    private sealed class Recorder
    {
        private readonly List<PublishedMessage> _published = [];

        internal IReadOnlyList<PublishedMessage> Published
        {
            get
            {
                lock (_published)
                {
                    return [.. _published];
                }
            }
        }

        internal void Add(PublishedMessage published)
        {
            lock (_published)
            {
                _published.Add(published);
            }
        }
    }

    // A channel whose publish is recorded and, unless overridden, confirmed at once.
    private static IChannel CreateChannel(Recorder recorder, bool open = true)
    {
        IChannel channel = Substitute.For<IChannel>();
        channel.IsOpen.Returns(open);
        channel.CloseAsync(Arg.Any<ushort>(), Arg.Any<string>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(Task.CompletedTask);
        channel.DisposeAsync().Returns(_ => ValueTask.CompletedTask);
        channel.BasicPublishAsync(
                Arg.Any<string>(), Arg.Any<string>(), Arg.Any<bool>(), Arg.Any<BasicProperties>(),
                Arg.Any<ReadOnlyMemory<byte>>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                recorder.Add(new PublishedMessage(
                    call.ArgAt<string>(0),
                    call.ArgAt<string>(1),
                    call.ArgAt<bool>(2),
                    call.ArgAt<BasicProperties>(3),
                    call.ArgAt<ReadOnlyMemory<byte>>(4).ToArray()));
                return ValueTask.CompletedTask;
            });
        return channel;
    }

    private static void SetPublish(IChannel channel, Func<CancellationToken, ValueTask> behaviour) =>
        channel.BasicPublishAsync(
                Arg.Any<string>(), Arg.Any<string>(), Arg.Any<bool>(), Arg.Any<BasicProperties>(),
                Arg.Any<ReadOnlyMemory<byte>>(), Arg.Any<CancellationToken>())
            .Returns(call => behaviour(call.ArgAt<CancellationToken>(5)));

    private static IChannel CreateFailingChannel(Exception failure)
    {
        IChannel channel = CreateChannel(new Recorder());
        SetPublish(channel, _ => ValueTask.FromException(failure));
        return channel;
    }

    private static IChannel CreateHangingChannel()
    {
        IChannel channel = CreateChannel(new Recorder());
        SetPublish(channel, ct => new ValueTask(Task.Delay(Timeout.Infinite, ct)));
        return channel;
    }

    private static InboundMessage CreateMessage(
        Dictionary<string, string>? extra = null,
        ReadOnlySequence<byte>? body = null,
        string messageId = "7a1f5a0e-1d2b-4c1a-9b53-0d3b9a1d6c11")
    {
        var headers = new Dictionary<string, string>
        {
            [ChannelIdHeader] = "c1",
            ["message-id"] = messageId,
        };
        if (extra is not null)
        {
            foreach (KeyValuePair<string, string> pair in extra)
            {
                headers[pair.Key] = pair.Value;
            }
        }

        return new InboundMessage(messageId, headers, body ?? new ReadOnlySequence<byte>(new byte[] { 1, 2, 3 }), 7);
    }

    private static async Task<bool> CompletesWhileAdvancingAsync(Task task, FakeTimeProvider time)
    {
        var stopwatch = Stopwatch.StartNew();
        while (!task.IsCompleted && stopwatch.Elapsed < HangGuard)
        {
            time.Advance(TimeSpan.FromSeconds(1));
            await Task.Delay(10);
        }

        return task.IsCompleted;
    }

    // Runs one redelivery whose confirm never arrives, advancing the fake clock until it ends in a timeout.
    private static async Task ExpectTimeoutAsync(Rig rig)
    {
        using InboundMessage message = CreateMessage();
        Task call = rig.Adapter.RedeliverAsync(message, 1, Delay).AsTask();
        (await CompletesWhileAdvancingAsync(call, rig.Time)).Should().BeTrue();
        await call.Awaiting(t => t).Should().ThrowAsync<TimeoutException>();
    }

    // Completes when the channel's close or dispose is first called (the detached close runs in the background).
    private static Task SignalOnClose(IChannel channel)
    {
        var signal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        channel.CloseAsync(Arg.Any<ushort>(), Arg.Any<string>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                signal.TrySetResult();
                return Task.CompletedTask;
            });
        channel.DisposeAsync().Returns(_ =>
        {
            signal.TrySetResult();
            return ValueTask.CompletedTask;
        });
        return signal.Task;
    }

    private static Task ReceivedClose(IChannel channel, int count) =>
        channel.Received(count).CloseAsync(
            Arg.Any<ushort>(), Arg.Any<string>(), Arg.Any<bool>(), Arg.Any<CancellationToken>());

    // ── Published copy ────────────────────────────────────────────────────────

    [Fact]
    public async Task RedeliverAsync_WhenConfirmed_CompletesAndPublishesToLevelQueue()
    {
        var recorder = new Recorder();
        IChannel channel = CreateChannel(recorder);
        await using var rig = new Rig((_, _) => Task.FromResult(channel));
        using InboundMessage message = CreateMessage(new Dictionary<string, string>
        {
            ["x-death"] = "[]",
            ["x-opt-delivery-time"] = "123",
            ["traceparent"] = "00-aaaa-bbbb-01",
            ["tenant"] = "t1",
        });

        await rig.Adapter.RedeliverAsync(message, 1, Delay);

        PublishedMessage published = recorder.Published.Should().ContainSingle().Subject;
        published.Exchange.Should().BeEmpty();
        published.RoutingKey.Should().Be("orders.delayed-redelivery.30s");
        published.Mandatory.Should().BeTrue();
        published.Body.Should().Equal(1, 2, 3);
        published.Properties.Persistent.Should().BeTrue();
        IDictionary<string, object?> headers = published.Properties.Headers!;
        headers.Keys.Should().NotContain("x-death")
            .And.NotContain("x-opt-delivery-time")
            .And.NotContain(ChannelIdHeader);
        headers.Keys.Where(k => k.StartsWith("BW-", StringComparison.Ordinal))
            .Should().BeEquivalentTo(DelayedRedeliveryHeaders.Count, DelayedRedeliveryHeaders.Deferrals);
        headers["traceparent"].Should().Be("00-aaaa-bbbb-01");
        headers["tenant"].Should().Be("t1");
        headers[DelayedRedeliveryHeaders.Count].Should().Be("1");
        headers[DelayedRedeliveryHeaders.Deferrals].Should().Be("0");
        await channel.DidNotReceiveWithAnyArgs().BasicAckAsync(default, default, default);
        await channel.DidNotReceiveWithAnyArgs().BasicNackAsync(default, default, default, default);
    }

    [Fact]
    public async Task RedeliverAsync_CcAndBccHeaders_AreNotPublished()
    {
        var recorder = new Recorder();
        IChannel channel = CreateChannel(recorder);
        await using var rig = new Rig((_, _) => Task.FromResult(channel));
        using InboundMessage message = CreateMessage(new Dictionary<string, string>
        {
            ["CC"] = "a", ["BCC"] = "b", ["bcc"] = "c",
        });

        await rig.Adapter.RedeliverAsync(message, 1, Delay);

        recorder.Published.Single().Properties.Headers!.Keys
            .Should().NotContain(["CC", "BCC", "bcc"]);
    }

    [Fact]
    public async Task RedeliverAsync_MultiSegmentBody_PublishesContiguousCopy()
    {
        var recorder = new Recorder();
        IChannel channel = CreateChannel(recorder);
        await using var rig = new Rig((_, _) => Task.FromResult(channel));
        var first = new BufferSegment(new byte[] { 1, 2, 3 });
        BufferSegment last = first.Append(new byte[] { 4, 5 });
        var body = new ReadOnlySequence<byte>(first, 0, last, last.Memory.Length);
        using InboundMessage message = CreateMessage(body: body);

        await rig.Adapter.RedeliverAsync(message, 1, Delay);

        recorder.Published.Single().Body.Should().Equal(1, 2, 3, 4, 5);
    }

    private sealed class BufferSegment : ReadOnlySequenceSegment<byte>
    {
        internal BufferSegment(ReadOnlyMemory<byte> memory) => Memory = memory;

        internal BufferSegment Append(ReadOnlyMemory<byte> memory)
        {
            var next = new BufferSegment(memory) { RunningIndex = RunningIndex + Memory.Length };
            Next = next;
            return next;
        }
    }

    // ── Outcome mapping ───────────────────────────────────────────────────────

    [Fact]
    public async Task RedeliverAsync_WhenBrokerNacks_ThrowsRejectedWithConfirmNackReason()
    {
        await using var rig = new Rig((_, _) => Task.FromResult(CreateFailingChannel(new PublishException(1UL, isReturn: false))));
        using InboundMessage message = CreateMessage();

        Func<Task> act = async () => await rig.Adapter.RedeliverAsync(message, 2, Delay);

        DelayedRedeliveryRejectedException ex =
            (await act.Should().ThrowAsync<DelayedRedeliveryRejectedException>()).Which;
        ex.Reason.Should().Be("confirm_nack");
        ex.EndpointName.Should().Be(Endpoint);
        ex.Level.Should().Be(2);
    }

    [Fact]
    public async Task RedeliverAsync_WhenReturned_ThrowsRejectedWithReturnedReason()
    {
        await using var rig = new Rig((_, _) => Task.FromResult(CreateFailingChannel(new PublishException(1UL, isReturn: true))));
        using InboundMessage message = CreateMessage();

        Func<Task> act = async () => await rig.Adapter.RedeliverAsync(message, 1, Delay);

        (await act.Should().ThrowAsync<DelayedRedeliveryRejectedException>()).Which.Reason.Should().Be("returned");
    }

    [Fact]
    public async Task RedeliverAsync_WhenConfirmTimesOut_ThrowsAmbiguousNotRejected()
    {
        await using var rig = new Rig((_, _) => Task.FromResult(CreateHangingChannel()));
        using InboundMessage message = CreateMessage();

        Task call = rig.Adapter.RedeliverAsync(message, 1, Delay).AsTask();
        (await CompletesWhileAdvancingAsync(call, rig.Time)).Should().BeTrue();

        Exception? failure = await Record.ExceptionAsync(() => call);
        failure.Should().BeOfType<TimeoutException>();
    }

    [Fact]
    public async Task RedeliverAsync_WhenPublishFailsUnexpectedly_ThrowsTransportExceptionAndReplacesChannel()
    {
        var channels = new Queue<IChannel>([CreateFailingChannel(new InvalidOperationException("boom")), CreateChannel(new Recorder())]);
        await using var rig = new Rig((_, _) => Task.FromResult(channels.Dequeue()));
        using InboundMessage message = CreateMessage();

        Func<Task> first = async () => await rig.Adapter.RedeliverAsync(message, 1, Delay);
        await first.Should().ThrowAsync<BareWireTransportException>();
        await rig.Adapter.RedeliverAsync(message, 1, Delay);

        rig.FactoryCalls.Should().Be(2);
    }

    [Fact]
    public async Task RedeliverAsync_WhenChannelIsClosedByBroker_ThrowsTransportExceptionAndReplacesChannel()
    {
        var closed = new AlreadyClosedException(new ShutdownEventArgs(ShutdownInitiator.Library, 504, "closed"));
        var channels = new Queue<IChannel>([CreateFailingChannel(closed), CreateChannel(new Recorder())]);
        await using var rig = new Rig((_, _) => Task.FromResult(channels.Dequeue()));
        using InboundMessage message = CreateMessage();

        Func<Task> first = async () => await rig.Adapter.RedeliverAsync(message, 1, Delay);
        await first.Should().ThrowAsync<BareWireTransportException>();
        await rig.Adapter.RedeliverAsync(message, 1, Delay);

        rig.FactoryCalls.Should().Be(2);
    }

    [Fact]
    public async Task RedeliverAsync_CallerCancelled_ThrowsOperationCanceled()
    {
        await using var rig = new Rig((_, _) => Task.FromResult(CreateHangingChannel()));
        using InboundMessage message = CreateMessage();
        using var cts = new CancellationTokenSource();

        Task call = rig.Adapter.RedeliverAsync(message, 1, Delay, cts.Token).AsTask();
        await cts.CancelAsync();

        Exception? failure = await Record.ExceptionAsync(() => call.WaitAsync(HangGuard));
        failure.Should().BeAssignableTo<OperationCanceledException>();
    }

    // ── Rejections before any publish ─────────────────────────────────────────

    [Fact]
    public async Task RedeliverAsync_DelayNotWholeSeconds_ThrowsRejectedWithoutPublishing()
    {
        await using var rig = new Rig();
        using InboundMessage message = CreateMessage();

        Func<Task> act = async () => await rig.Adapter.RedeliverAsync(message, 1, TimeSpan.FromMilliseconds(1500));

        (await act.Should().ThrowAsync<DelayedRedeliveryRejectedException>())
            .Which.Reason.Should().Be("delay_not_whole_seconds");
        rig.FactoryCalls.Should().Be(0);
    }

    [Fact]
    public async Task RedeliverAsync_LevelQueueNameTooLong_ThrowsRejectedWithoutPublishing()
    {
        string longEndpoint = new('q', 250);
        await using var rig = new Rig(registerConsumer: false);
        rig.RegisterConsumer(longEndpoint);
        using InboundMessage message = CreateMessage();

        Func<Task> act = async () => await rig.Adapter.RedeliverAsync(message, 1, Delay);

        (await act.Should().ThrowAsync<DelayedRedeliveryRejectedException>())
            .Which.Reason.Should().Be("queue_name_too_long");
        rig.FactoryCalls.Should().Be(0);
    }

    public static TheoryData<string, string> TooLongProperties() => new()
    {
        { "message-id", new string('m', 256) },
        { "correlation-id", new string('c', 256) },
        { "content-type", new string('t', 256) },
        { "BW-MessageType", new string('y', 256) },
        { "ReplyTo", new string('r', 256) },
        { "message-id", new string('é', 128) },
        { new string('k', 256), "v" },
    };

    [Theory]
    [MemberData(nameof(TooLongProperties))]
    public async Task RedeliverAsync_PropertyOrHeaderKeyAbove255Bytes_ThrowsRejectedWithoutChannelOrPublish(
        string headerName, string value)
    {
        var recorder = new Recorder();
        IChannel channel = CreateChannel(recorder);
        await using var rig = new Rig((_, _) => Task.FromResult(channel));
        using InboundMessage message = CreateMessage(new Dictionary<string, string> { [headerName] = value });

        Func<Task> act = async () => await rig.Adapter.RedeliverAsync(message, 1, Delay);

        (await act.Should().ThrowAsync<DelayedRedeliveryRejectedException>())
            .Which.Reason.Should().Be("property_too_long");
        rig.FactoryCalls.Should().Be(0);
        recorder.Published.Should().BeEmpty();
        await channel.DidNotReceive().BasicPublishAsync(
            Arg.Any<string>(), Arg.Any<string>(), Arg.Any<bool>(), Arg.Any<BasicProperties>(),
            Arg.Any<ReadOnlyMemory<byte>>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task RedeliverAsync_PropertyOf255Bytes_IsPublished()
    {
        var recorder = new Recorder();
        IChannel channel = CreateChannel(recorder);
        await using var rig = new Rig((_, _) => Task.FromResult(channel));
        using InboundMessage message = CreateMessage(
            new Dictionary<string, string> { ["correlation-id"] = new string('c', 255) });

        await rig.Adapter.RedeliverAsync(message, 1, Delay);

        recorder.Published.Single().Properties.CorrelationId.Should().HaveLength(255);
    }

    [Fact]
    public async Task RedeliverAsync_UnknownConsumerChannel_ThrowsAmbiguous()
    {
        await using var rig = new Rig(registerConsumer: false);
        using InboundMessage message = CreateMessage();

        Func<Task> act = async () => await rig.Adapter.RedeliverAsync(message, 1, Delay);

        await act.Should().ThrowAsync<InvalidOperationException>();
        rig.FactoryCalls.Should().Be(0);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public async Task RedeliverAsync_InvalidLevel_ThrowsArgumentOutOfRange(int level)
    {
        await using var rig = new Rig();
        using InboundMessage message = CreateMessage();

        Func<Task> act = async () => await rig.Adapter.RedeliverAsync(message, level, Delay);

        await act.Should().ThrowAsync<ArgumentOutOfRangeException>();
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-5)]
    public async Task RedeliverAsync_NonPositiveDelay_ThrowsArgumentOutOfRange(int seconds)
    {
        await using var rig = new Rig();
        using InboundMessage message = CreateMessage();

        Func<Task> act = async () => await rig.Adapter.RedeliverAsync(message, 1, TimeSpan.FromSeconds(seconds));

        await act.Should().ThrowAsync<ArgumentOutOfRangeException>();
    }

    [Fact]
    public async Task RedeliverAsync_DelayAboveMaxDelay_ThrowsArgumentOutOfRange()
    {
        await using var rig = new Rig();
        using InboundMessage message = CreateMessage();

        Func<Task> act = async () =>
            await rig.Adapter.RedeliverAsync(message, 1, rig.Adapter.MaxDelay + TimeSpan.FromSeconds(1));

        await act.Should().ThrowAsync<ArgumentOutOfRangeException>();
    }

    [Fact]
    public async Task RedeliverAsync_NullMessage_ThrowsArgumentNull()
    {
        await using var rig = new Rig();

        Func<Task> act = async () => await rig.Adapter.RedeliverAsync(null!, 1, Delay);

        await act.Should().ThrowAsync<ArgumentNullException>();
    }

    [Fact]
    public async Task RedeliverAsync_AfterDispose_ThrowsObjectDisposed()
    {
        var rig = new Rig();
        await rig.DisposeAsync();
        using InboundMessage message = CreateMessage();

        Func<Task> act = async () => await rig.Adapter.RedeliverAsync(message, 1, Delay);

        await act.Should().ThrowAsync<ObjectDisposedException>();
        rig.FactoryCalls.Should().Be(0);
    }

    // ── Channel acquisition ───────────────────────────────────────────────────

    [Fact]
    public async Task RedeliverAsync_ReusesLongLivedChannelPerEndpoint()
    {
        await using var rig = new Rig();
        rig.RegisterConsumer("billing", "c2");
        using InboundMessage orders = CreateMessage();
        using InboundMessage billing = CreateMessage(new Dictionary<string, string> { [ChannelIdHeader] = "c2" });

        await rig.Adapter.RedeliverAsync(orders, 1, Delay);
        await rig.Adapter.RedeliverAsync(orders, 1, Delay);
        rig.FactoryCalls.Should().Be(1);
        await rig.Adapter.RedeliverAsync(billing, 1, Delay);

        rig.FactoryCalls.Should().Be(2);
    }

    [Fact]
    public async Task RedeliverAsync_WhenChannelCreationHangs_TimesOutWithinConfirmTimeout()
    {
        CancellationToken factoryToken = default;
        await using var rig = new Rig((ct, _) =>
        {
            factoryToken = ct;
            return Task.Delay(Timeout.Infinite, ct).ContinueWith<IChannel>(
                _ => throw new InvalidOperationException("unreachable"), TaskScheduler.Default);
        });
        using InboundMessage message = CreateMessage();

        Task call = rig.Adapter.RedeliverAsync(message, 1, Delay).AsTask();
        (await CompletesWhileAdvancingAsync(call, rig.Time)).Should().BeTrue();

        (await Record.ExceptionAsync(() => call)).Should().BeOfType<TimeoutException>();
        factoryToken.IsCancellationRequested.Should().BeTrue();
    }

    [Fact]
    public async Task RedeliverAsync_WhenEntrySemaphoreHeld_TimesOutWithinConfirmTimeout()
    {
        await using var rig = new Rig((ct, _) => Task.Delay(Timeout.Infinite, ct).ContinueWith<IChannel>(
            _ => throw new InvalidOperationException("unreachable"), TaskScheduler.Default));
        using InboundMessage first = CreateMessage();
        using InboundMessage second = CreateMessage();

        Task holder = rig.Adapter.RedeliverAsync(first, 1, Delay).AsTask();
        Task waiter = rig.Adapter.RedeliverAsync(second, 1, Delay).AsTask();
        (await CompletesWhileAdvancingAsync(Task.WhenAll(Settled(holder), Settled(waiter)), rig.Time))
            .Should().BeTrue();

        (await Record.ExceptionAsync(() => holder)).Should().BeOfType<TimeoutException>();
        (await Record.ExceptionAsync(() => waiter)).Should().BeOfType<TimeoutException>();
    }

    private static async Task Settled(Task task)
    {
        try
        {
            await task;
        }
        catch (Exception)
        {
            // The outcome is asserted by the caller.
        }
    }

    [Fact]
    public async Task RedeliverAsync_FactoryIgnoresTokenAndFinishesAfterTimeout_ThrowsTimeoutWithoutPublishAndClosesLateChannel()
    {
        var late = new TaskCompletionSource<IChannel>(TaskCreationOptions.RunContinuationsAsynchronously);
        var recorder = new Recorder();
        IChannel lateChannel = CreateChannel(recorder);
        var disposed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        lateChannel.DisposeAsync().Returns(_ =>
        {
            disposed.TrySetResult();
            return ValueTask.CompletedTask;
        });
        await using var rig = new Rig((_, _) => late.Task);
        using InboundMessage message = CreateMessage();

        Task call = rig.Adapter.RedeliverAsync(message, 1, Delay).AsTask();
        (await CompletesWhileAdvancingAsync(call, rig.Time)).Should().BeTrue();
        late.SetResult(lateChannel);

        (await Record.ExceptionAsync(() => call)).Should().BeOfType<TimeoutException>();
        await disposed.Task.WaitAsync(HangGuard);
        recorder.Published.Should().BeEmpty();
    }

    [Fact]
    public async Task RedeliverAsync_ClosedChannel_IsHandedToCloseNotOverwritten()
    {
        IChannel closed = CreateChannel(new Recorder(), open: false);
        Task disposed = SignalOnClose(closed);
        var channels = new Queue<IChannel>([closed, CreateChannel(new Recorder())]);
        await using var rig = new Rig((_, _) => Task.FromResult(channels.Dequeue()));
        using InboundMessage message = CreateMessage();

        // The first channel is already closed when the first call reaches the publish; the next call replaces it.
        await rig.Adapter.RedeliverAsync(message, 1, Delay);
        await rig.Adapter.RedeliverAsync(message, 1, Delay);

        rig.FactoryCalls.Should().Be(2);
        await disposed.WaitAsync(HangGuard);
        await closed.Received(1).DisposeAsync();
        await ReceivedClose(closed, 0); // IsOpen is false: only the dispose is needed, like the adapter's helpers
    }

    [Fact]
    public async Task RedeliverAsync_WhenReplacedChannelCloseHangs_NextCallIsNotBlocked()
    {
        IChannel hung = CreateHangingChannel();
        hung.CloseAsync(Arg.Any<ushort>(), Arg.Any<string>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(_ => new TaskCompletionSource().Task);
        var channels = new Queue<IChannel>([hung, CreateChannel(new Recorder())]);
        var rig = new Rig((_, _) => Task.FromResult(channels.Dequeue()));

        for (int i = 0; i < 3; i++)
        {
            await ExpectTimeoutAsync(rig);
        }

        using InboundMessage message = CreateMessage();
        await rig.Adapter.RedeliverAsync(message, 1, Delay).AsTask().WaitAsync(HangGuard);

        rig.FactoryCalls.Should().Be(2);

        // The hung close is still pending: the adapter's dispose waits for it under its own bounded budget.
        (await CompletesWhileAdvancingAsync(rig.DisposeAsync().AsTask(), rig.Time)).Should().BeTrue();
    }

    [Fact]
    public async Task RedeliverAsync_AfterThreeConsecutiveTimeouts_CreatesNewChannel()
    {
        IChannel hung = CreateHangingChannel();
        Task closedSignal = SignalOnClose(hung);
        var channels = new Queue<IChannel>([hung, CreateChannel(new Recorder())]);
        await using var rig = new Rig((_, _) => Task.FromResult(channels.Dequeue()));

        for (int i = 0; i < 3; i++)
        {
            await ExpectTimeoutAsync(rig);
        }

        rig.FactoryCalls.Should().Be(1);
        using InboundMessage message = CreateMessage();
        await rig.Adapter.RedeliverAsync(message, 1, Delay);

        rig.FactoryCalls.Should().Be(2);
        await closedSignal.WaitAsync(HangGuard);
        await ReceivedClose(hung, 1);
    }

    [Fact]
    public async Task RedeliverAsync_ConfirmBetweenTimeouts_ResetsTimeoutCounter()
    {
        IChannel channel = CreateChannel(new Recorder());
        bool hang = true;
        SetPublish(channel, ct => hang ? new ValueTask(Task.Delay(Timeout.Infinite, ct)) : ValueTask.CompletedTask);
        await using var rig = new Rig((_, _) => Task.FromResult(channel));

        await ExpectTimeoutAsync(rig);
        await ExpectTimeoutAsync(rig);
        hang = false;
        using (InboundMessage message = CreateMessage())
        {
            await rig.Adapter.RedeliverAsync(message, 1, Delay);
        }

        hang = true;
        await ExpectTimeoutAsync(rig);
        await ExpectTimeoutAsync(rig);

        rig.FactoryCalls.Should().Be(1);
    }

    [Fact]
    public async Task RedeliverAsync_NackBetweenTimeouts_ResetsTimeoutCounter()
    {
        IChannel channel = CreateChannel(new Recorder());
        int mode = 0; // 0 hang, 1 nack
        SetPublish(channel, ct => mode == 0
            ? new ValueTask(Task.Delay(Timeout.Infinite, ct))
            : ValueTask.FromException(new PublishException(1UL, isReturn: false)));
        await using var rig = new Rig((_, _) => Task.FromResult(channel));

        await ExpectTimeoutAsync(rig);
        await ExpectTimeoutAsync(rig);
        mode = 1;
        using (InboundMessage message = CreateMessage())
        {
            Func<Task> nacked = async () => await rig.Adapter.RedeliverAsync(message, 1, Delay);
            await nacked.Should().ThrowAsync<DelayedRedeliveryRejectedException>();
        }

        mode = 0;
        await ExpectTimeoutAsync(rig);
        await ExpectTimeoutAsync(rig);

        rig.FactoryCalls.Should().Be(1);
    }

    [Fact]
    public async Task CreateDelayedRedeliveryChannel_AssignedAfterConstruction_IsUsed()
    {
        await using var rig = new Rig();
        int calls = 0;
        rig.Adapter.CreateDelayedRedeliveryChannel = _ =>
        {
            Interlocked.Increment(ref calls);
            return Task.FromResult(CreateChannel(new Recorder()));
        };
        using InboundMessage message = CreateMessage();

        await rig.Adapter.RedeliverAsync(message, 1, Delay);

        calls.Should().Be(1);
        rig.FactoryCalls.Should().Be(0);
    }

    [Fact]
    public void DelayedRedeliveryChannelOptions_HasConfirmTrackingAndNoRateLimiter()
    {
        CreateChannelOptions options = RabbitMqTransportAdapter.DelayedRedeliveryChannelOptions();

        options.PublisherConfirmationsEnabled.Should().BeTrue();
        options.PublisherConfirmationTrackingEnabled.Should().BeTrue();
        options.OutstandingPublisherConfirmationsRateLimiter.Should().BeNull();
    }

    // ── Capabilities and dispose ──────────────────────────────────────────────

    [Fact]
    public async Task Capabilities_IncludesDelayedRedelivery()
    {
        await using var rig = new Rig();

        rig.Adapter.Capabilities.HasFlag(TransportCapabilities.DelayedRedelivery).Should().BeTrue();
        rig.Adapter.Capabilities.HasFlag(TransportCapabilities.PublisherConfirms).Should().BeTrue();
    }

    [Fact]
    public async Task MaxDelay_EqualsBrokerTtlLimit()
    {
        await using var rig = new Rig();

        ((IDelayedRedeliveryTransport)rig.Adapter).MaxDelay.Should().Be(TimeSpan.FromMilliseconds(4_294_967_295));
    }

    [Fact]
    public async Task DisposeAsync_ClosesDelayedRedeliveryChannels()
    {
        IChannel channel = CreateChannel(new Recorder());
        var rig = new Rig((_, _) => Task.FromResult(channel));
        using InboundMessage message = CreateMessage();
        await rig.Adapter.RedeliverAsync(message, 1, Delay);

        await rig.DisposeAsync();

        await ReceivedClose(channel, 1);
        await channel.Received(1).DisposeAsync();
    }

    [Fact]
    public async Task DisposeAsync_HungChannelClose_CompletesWithinShutdownBudget()
    {
        IChannel orders = CreateChannel(new Recorder());
        IChannel billing = CreateChannel(new Recorder());
        foreach (IChannel hung in new[] { orders, billing })
        {
            hung.CloseAsync(Arg.Any<ushort>(), Arg.Any<string>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
                .Returns(_ => new TaskCompletionSource().Task);
        }

        var queue = new Queue<IChannel>([orders, billing]);
        var rig = new Rig((_, _) => Task.FromResult(queue.Dequeue()));
        rig.RegisterConsumer("billing", "c2");
        using InboundMessage ordersMessage = CreateMessage();
        using InboundMessage billingMessage = CreateMessage(new Dictionary<string, string> { [ChannelIdHeader] = "c2" });
        await rig.Adapter.RedeliverAsync(ordersMessage, 1, Delay);
        await rig.Adapter.RedeliverAsync(billingMessage, 1, Delay);

        Task dispose = rig.DisposeAsync().AsTask();

        (await CompletesWhileAdvancingAsync(dispose, rig.Time)).Should().BeTrue();
        await ReceivedClose(orders, 1);
        await ReceivedClose(billing, 1);
    }

    // ── Logging ───────────────────────────────────────────────────────────────

    [Fact]
    public async Task RedeliverAsync_WhenRejected_LogsGuidMessageIdButNeverANonGuidValue()
    {
        var logger = new CapturingLogger<RabbitMqTransportAdapter>();
        await using var rig = new Rig(
            (_, _) => Task.FromResult(CreateFailingChannel(new PublishException(1UL, isReturn: true))),
            logger);
        string guid = Guid.NewGuid().ToString();
        using InboundMessage guidMessage = CreateMessage(messageId: guid);
        using InboundMessage hostile = CreateMessage(messageId: "secret-token-value");

        await Record.ExceptionAsync(async () => await rig.Adapter.RedeliverAsync(guidMessage, 1, Delay));
        await Record.ExceptionAsync(async () => await rig.Adapter.RedeliverAsync(hostile, 1, Delay));

        string[] messages = [.. logger.Entries.Select(e => e.Message)];
        messages.Should().Contain(m => m.Contains(guid, StringComparison.OrdinalIgnoreCase));
        messages.Should().NotContain(m => m.Contains("secret-token-value", StringComparison.Ordinal));
    }

    // ── Type visibility ───────────────────────────────────────────────────────

    [Fact]
    public void NewTransportTypes_AreNotPublic()
    {
        Type[] types =
        [
            typeof(DelayedRedeliveryChannelSet),
            typeof(DelayedRedeliveryChannelSet.Entry),
            typeof(ChannelLease),
            typeof(TimeoutCancellationPool),
            typeof(DelayedRedeliveryCopyHeaders),
        ];

        types.Where(t => t.IsVisible).Should().BeEmpty();
    }
}
