using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Threading.Channels;
using AwesomeAssertions;
using BareWire.Abstractions;
using BareWire.Abstractions.Observability;
using BareWire.Abstractions.Serialization;
using BareWire.Bus;
using BareWire.FlowControl;
using BareWire.Pipeline;
using BareWire.Serialization;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace BareWire.UnitTests.Core.Bus;

/// <summary>
/// Metrics and logs are side effects: when a metric listener or a logging provider throws, a publish still succeeds,
/// the byte budget is still released and the publisher loop keeps running.
/// </summary>
public sealed class BareWireBusTelemetryFailureTests
{
    private const int BodyLength = 4;

    public static MatrixTheoryData<string, string> FailuresAndPaths => new(
        ["Pending+1", "Pending-1", "Published", "StartActivity", "InjectContext", "StopActivity", "All"],
        ["Publish", "PublishRaw", "Send", "SendRaw", "Respond"]);

    private static BareWireBus CreateBus(
        RecordingTransportAdapter transport,
        IBareWireInstrumentation instrumentation,
        ILogger<BareWireBus>? logger = null,
        int maxPendingPublishes = 100,
        long maxPendingBytes = 1024,
        BoundedChannelFullMode fullMode = BoundedChannelFullMode.Wait)
    {
        IMessageSerializer serializer = Substitute.For<IMessageSerializer>();
        serializer.ContentType.Returns("application/json");
        serializer.When(s => s.Serialize(Arg.Any<BusTestMessage>(), Arg.Any<IBufferWriter<byte>>()))
            .Do(call => call.ArgAt<IBufferWriter<byte>>(1).Write(
                Body(int.Parse(call.ArgAt<BusTestMessage>(0).Value, CultureInfo.InvariantCulture))));

        MessagePipeline pipeline = new(
            new MiddlewareChain([]),
            Substitute.For<IDeserializerResolver>(),
            NullLogger<MessagePipeline>.Instance,
            new NullInstrumentation());

        return new BareWireBus(
            transport,
            new DefaultSerializerResolver(serializer),
            pipeline,
            new FlowController(NullLogger<FlowController>.Instance),
            new PublishFlowControlOptions
            {
                MaxPendingPublishes = maxPendingPublishes,
                MaxPendingBytes = maxPendingBytes,
                FullMode = fullMode,
            },
            logger ?? NullLogger<BareWireBus>.Instance,
            instrumentation,
            publisherRetryInitialDelay: TimeSpan.FromMilliseconds(1));
    }

    private static byte[] Body(int id)
    {
        byte[] body = new byte[BodyLength];
        BinaryPrimitives.WriteInt32LittleEndian(body, id);
        return body;
    }

    private static async Task WriteAsync(BareWireBus bus, string path, int id, CancellationToken cancellationToken)
    {
        ISendEndpoint endpoint = await bus.GetSendEndpoint(new Uri("queue://localhost/orders"), cancellationToken);
        BusTestMessage message = new(id.ToString(CultureInfo.InvariantCulture));
        await (path switch
        {
            "Publish" => bus.PublishAsync(message, cancellationToken),
            "PublishRaw" => bus.PublishRawAsync(Body(id), "application/octet-stream", cancellationToken),
            "Send" => endpoint.SendAsync(message, cancellationToken),
            "SendRaw" => endpoint.SendRawAsync(Body(id), "application/octet-stream", cancellationToken),
            "Respond" => ((IResponseSendEndpoint)endpoint).SendResponseAsync(message, cancellationToken),
            _ => throw new ArgumentOutOfRangeException(nameof(path), path, null),
        });
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(5));
        while (!condition() && !deadline.IsCancellationRequested)
            await Task.Delay(5, CancellationToken.None);
    }

    [Theory]
    [MemberData(nameof(FailuresAndPaths))]
    public async Task WritePath_MetricThrows_EveryMessageIsSentAndTheBudgetIsReleased(string failOn, string path)
    {
        // The budget fits one message, so a leaked body or a dead publisher loop blocks the next write.
        RecordingTransportAdapter transport = new();
        BareWireBus bus = CreateBus(transport, new FailingInstrumentation(failOn), maxPendingBytes: BodyLength);
        bus.StartPublishing();

        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(5));
        for (int id = 1; id <= 3; id++)
            await WriteAsync(bus, path, id, deadline.Token);

        await bus.DisposeAsync();

        transport.SentIds.Should().Equal(1, 2, 3);
        bus.PendingBytes.Should().Be(0);
    }

    [Theory]
    [InlineData(BoundedChannelFullMode.DropWrite, 1)]
    [InlineData(BoundedChannelFullMode.DropNewest, 2)]
    [InlineData(BoundedChannelFullMode.DropOldest, 2)]
    public async Task PublishRawAsync_RejectionMetricThrowsInDropMode_PublishCompletesAndTheBudgetIsReleased(
        BoundedChannelFullMode fullMode, int survivor)
    {
        RecordingTransportAdapter transport = new();
        BareWireBus bus = CreateBus(
            transport, new FailingInstrumentation("Rejected"), maxPendingPublishes: 1, fullMode: fullMode);

        // Loop not started: the second message finds the channel full.
        await bus.PublishRawAsync(Body(1), "application/octet-stream", CancellationToken.None);
        await bus.PublishRawAsync(Body(2), "application/octet-stream", CancellationToken.None);
        bus.PendingBytes.Should().Be(BodyLength);

        bus.StartPublishing();
        await bus.DisposeAsync();

        transport.SentIds.Should().Equal(survivor);
        bus.PendingBytes.Should().Be(0);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PublishRawAsync_MetricThrowsWhileABlockedWriteIsUndone_ReportsTheRealReason(bool cancelled)
    {
        RecordingTransportAdapter transport = new();
        BareWireBus bus = CreateBus(transport, new FailingInstrumentation("Pending-1"), maxPendingPublishes: 1);
        using CancellationTokenSource cts = new();
        await bus.PublishRawAsync(Body(1), "application/octet-stream", CancellationToken.None);
        Task blocked = bus.PublishRawAsync(Body(2), "application/octet-stream", cts.Token);

        Func<Task> act = () => blocked;
        if (cancelled)
        {
            await cts.CancelAsync();
            await act.Should().ThrowAsync<OperationCanceledException>();
        }
        else
        {
            await bus.DisposeAsync();
            await act.Should().ThrowAsync<ChannelClosedException>();
        }

        bus.PendingBytes.Should().Be(BodyLength, "only the buffered message is still counted");
        await bus.DisposeAsync();
    }

    [Fact]
    public async Task PublishRawAsync_HealthAlertLoggerThrows_PublishCompletes()
    {
        RecordingTransportAdapter transport = new();
        BareWireBus bus = CreateBus(
            transport,
            new NullInstrumentation(),
            new ThrowingLogger<BareWireBus>(),
            maxPendingPublishes: 1,
            maxPendingBytes: 8);
        ISendEndpoint endpoint = await bus.GetSendEndpoint(
            new Uri("queue://localhost/orders"), CancellationToken.None);

        // One message uses the whole byte budget, above the 90% alert threshold.
        bus.StartPublishing();
        await endpoint.SendRawAsync(new byte[8], "application/octet-stream", CancellationToken.None);
        await bus.DisposeAsync();

        transport.SentIds.Should().ContainSingle();
        bus.PendingBytes.Should().Be(0);
    }

    [Fact]
    public async Task PublishRawAsync_LoggerThrowsWhileASendIsRetried_ThePublisherLoopKeepsRunning()
    {
        int attempts = 0;
        RecordingTransportAdapter transport = new()
        {
            OnSend = _ => ++attempts == 1
                ? Task.FromException(new InvalidOperationException("transient"))
                : Task.CompletedTask,
        };
        BareWireBus bus = CreateBus(transport, new NullInstrumentation(), new ThrowingLogger<BareWireBus>());
        bus.StartPublishing();

        await bus.PublishRawAsync(Body(1), "application/octet-stream", CancellationToken.None);
        await WaitUntilAsync(() => bus.PendingBytes == 0);
        await bus.PublishRawAsync(Body(2), "application/octet-stream", CancellationToken.None);
        await WaitUntilAsync(() => bus.PendingBytes == 0);

        bus.PendingBytes.Should().Be(0);
        await bus.DisposeAsync();
        transport.SentIds.Should().Equal(1, 2);
    }

    [Fact]
    public async Task PublishRawAsync_MetricsKeepThrowing_LogsOneWarning()
    {
        CollectingLogger logger = new();
        BareWireBus bus = CreateBus(new RecordingTransportAdapter(), new FailingInstrumentation("All"), logger);
        bus.StartPublishing();

        for (int id = 1; id <= 3; id++)
            await bus.PublishRawAsync(Body(id), "application/octet-stream", CancellationToken.None);
        await bus.DisposeAsync();

        (LogLevel level, string message) = logger.Entries.Should().ContainSingle().Which;
        level.Should().Be(LogLevel.Warning);
        message.Should().Contain(nameof(InvalidOperationException)).And.NotContain("listener failed");
    }

    [Theory]
    [InlineData("Publish")]
    [InlineData("PublishRaw")]
    [InlineData("Send")]
    [InlineData("SendRaw")]
    [InlineData("Respond")]
    public async Task WritePath_ListenerThrowsWhenTheSpanEnds_LeavesTheCallersActivityCurrent(string path)
    {
        BareWireBus bus = CreateBus(new RecordingTransportAdapter(), new FailingInstrumentation("StopActivity"));
        using Activity caller = new Activity("caller").Start();

        await WriteAsync(bus, path, 1, CancellationToken.None);

        Activity.Current.Should().BeSameAs(caller);
        await bus.DisposeAsync();
    }

    private sealed class CollectingLogger : ILogger<BareWireBus>
    {
        public ConcurrentQueue<(LogLevel Level, string Message)> Entries { get; } = new();

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
            => Entries.Enqueue((logLevel, formatter(state, exception)));
    }
}
