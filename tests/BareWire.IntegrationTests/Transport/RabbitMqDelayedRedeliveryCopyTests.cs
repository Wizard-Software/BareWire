using System.Globalization;
using AwesomeAssertions;
using BareWire.IntegrationTests.Outbox;
using BareWire.Transport.RabbitMQ;
using BareWire.Transport.RabbitMQ.Internal;
using RabbitMQ.Client;

namespace BareWire.IntegrationTests.Transport;

/// <summary>
/// Tests of the properties of a delayed redelivery copy on a real broker: the broker-interpreted <c>CC</c> and
/// <c>BCC</c> headers are not copied, a header that grows when it is re-encoded is judged against the negotiated
/// <c>frame_max</c>, and an interrupted creation of the confirm channel does not block a later redelivery.
/// Publication is always raw (see <see cref="RabbitMqDelayedRedeliveryHarness"/>).
/// </summary>
/// <param name="fixture">The shared Aspire fixture (one broker for the whole delayed redelivery collection).</param>
/// <param name="output">The test output; only queue names and numbers are written to it.</param>
[Collection(RabbitMqDelayedRedeliveryIsolation.Name)]
[Trait("Category", "Integration")]
public sealed class RabbitMqDelayedRedeliveryCopyTests(AspireFixture fixture, ITestOutputHelper output)
{
    private const string BlobHeader = "test-blob";

    // The frame_max requested by the client; the broker negotiates the minimum of its own value and this one.
    private const uint RequestedFrameMax = 8192;

    // Distance below the limit the boundary copy is sized to (the estimate is exact up to the 3-byte growth step).
    private const int BoundaryMargin = 8;

    private static readonly TimeSpan TestTimeout = TimeSpan.FromSeconds(90);
    private static readonly TimeSpan WaitLimit = TimeSpan.FromSeconds(45);
    private static readonly TimeSpan MetricLimit = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task Copy_DoesNotCarryCcOrBccHeaders()
    {
        using var cts = NewTestCts();
        await using var harness = new RabbitMqDelayedRedeliveryHarness(fixture);

        // A 30 s interval keeps the copy in the level queue while it is read.
        DrTopology topology = harness.NewTopology(
            "copy-cc",
            [TimeSpan.FromSeconds(30)],
            static t => t with { ExtraQueues = [$"{t.SourceQueue}.cc", $"{t.SourceQueue}.bcc"] });
        string level = topology.LevelQueues[0];
        string ccQueue = $"{topology.SourceQueue}.cc";
        string bccQueue = $"{topology.SourceQueue}.bcc";
        var scenario = new DrScenario { ShouldFail = static _ => true };
        await using DrBus bus = await harness.StartBusAsync(topology, scenario, ct: cts.Token);

        // CC and BCC are raw AMQP headers of the original publication (not header mappings): the broker routes
        // the original to the extra queues as well.
        var headers = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["CC"] = new List<object> { ccQueue },
            ["BCC"] = new List<object> { bccQueue },
        };
        await harness.PublishRawAsync(topology.SourceQueue, new DrPing("cc-1", "k"), headers, cts.Token);

        (await harness.WaitForCountAsync(level, 1, WaitLimit, cts.Token)).Should().BeTrue(
            because: "the failed delivery must be parked in the level queue");

        BasicGetResult copy = await harness.GetAsync(level, cts.Token)
            ?? throw new InvalidOperationException("The level queue reported a message but gave none.");
        IReadOnlyBasicProperties properties = copy.BasicProperties;

        properties.MessageId.Should().Be("cc-1");
        properties.Type.Should().Be(nameof(DrPing));
        RabbitMqDelayedRedeliveryHarness.ReadHeader(properties, "BW-DelayedRedeliveryCount").Should().Be("1");
        (properties.Headers ?? new Dictionary<string, object?>()).Keys.Should().NotContain(
            ["CC", "BCC"], because: "the copy must not be fanned out again by the broker");

        (await harness.MessageCountAsync(ccQueue, cts.Token)).Should().Be(
            1u, because: "only the original publication reached the CC queue");
        (await harness.MessageCountAsync(topology.DeadLetterQueue, cts.Token)).Should().Be(0u);
        output.WriteLine($"queues: source={topology.SourceQueue} cc={ccQueue} bcc={bccQueue}");
    }

    [Fact]
    public async Task Copy_HeaderGrowingPastNegotiatedFrameMax_IsDeadLetteredAsHeadersTooLarge()
    {
        using var cts = NewTestCts();
        await using var harness = new RabbitMqDelayedRedeliveryHarness(fixture);

        DrTopology topology = harness.NewTopology("copy-grow", TimeSpan.FromSeconds(5));
        string level = topology.LevelQueues[0];
        var scenario = new DrScenario { ShouldFail = static _ => true };
        var frame = new FrameProbe();
        await using DrBus bus = await harness.StartBusAsync(topology, scenario, FrameMaxOptions(frame), cts.Token);
        AssertFrameMaxNegotiated(frame);

        // 3000 bytes of invalid UTF-8 become 3000 x U+FFFD = 9000 bytes when the header is re-encoded: the original
        // frame fits 8192, the copy cannot.
        await harness.PublishRawAsync(
            topology.SourceQueue, new DrPing("grow-01", "k"), BlobHeaders(InvalidUtf8(3000)), cts.Token);

        (await harness.WaitForCountAsync(topology.DeadLetterQueue, 1, WaitLimit, cts.Token)).Should().BeTrue(
            because: "a copy that cannot fit the frame must end in the dead-letter queue");
        (await bus.WaitForMetricAsync(
                DelayedRedeliveryMetricsRecorder.Failed, 1, MetricLimit, cts.Token, reason: "publish_error"))
            .Should().BeTrue();

        BasicGetResult dead = await harness.GetAsync(topology.DeadLetterQueue, cts.Token)
            ?? throw new InvalidOperationException("The dead-letter queue reported a message but gave none.");
        dead.BasicProperties.MessageId.Should().Be("grow-01");
        dead.BasicProperties.Type.Should().Be(nameof(DrPing));

        (await harness.MessageCountAsync(level, cts.Token)).Should().Be(0u);
        scenario.Deliveries.Should().ContainSingle(because: "the oversized copy is refused before anything is published");
        bus.Metrics.Count(DelayedRedeliveryMetricsRecorder.Failed, reason: "publish_error").Should().Be(1);
        bus.Metrics.Count(DelayedRedeliveryMetricsRecorder.Failed, reason: "channel_closed").Should().Be(0);
        bus.Metrics.Count(DelayedRedeliveryMetricsRecorder.Scheduled).Should().Be(0);
    }

    [Fact]
    public async Task Copy_AsciiHeaderWithinFrameMax_IsRedelivered()
    {
        using var cts = NewTestCts();
        await using var harness = new RabbitMqDelayedRedeliveryHarness(fixture);

        DrTopology topology = harness.NewTopology("copy-ascii", TimeSpan.FromSeconds(2));
        var scenario = new DrScenario { ShouldFail = static d => d.RedeliveryCount == 0 };
        var frame = new FrameProbe();
        await using DrBus bus = await harness.StartBusAsync(topology, scenario, FrameMaxOptions(frame), cts.Token);
        AssertFrameMaxNegotiated(frame);

        // The same 8192 frame, an ASCII header that does not grow when it is re-encoded (negative control).
        await harness.PublishRawAsync(
            topology.SourceQueue, new DrPing("ascii-1", "k"), BlobHeaders(Enumerable.Repeat((byte)'a', 3000).ToArray()), cts.Token);

        (await scenario.WaitForAsync(s => s.Successes.Count >= 1, WaitLimit, cts.Token)).Should().BeTrue(
            because: "a copy within the frame must come back from the level queue");

        DrDelivery success = scenario.Successes.Should().ContainSingle().Subject;
        success.Id.Should().Be("ascii-1");
        success.RedeliveryCount.Should().Be(1);
        (await harness.MessageCountAsync(topology.DeadLetterQueue, cts.Token)).Should().Be(0u);
        (await bus.WaitForMetricAsync(
                DelayedRedeliveryMetricsRecorder.Scheduled, 1, MetricLimit, cts.Token, level: 1))
            .Should().BeTrue();
        bus.Metrics.Count(DelayedRedeliveryMetricsRecorder.Failed).Should().Be(0);
    }

    [Fact]
    public async Task Copy_HeaderGrowthWithinFrameMax_IsRedelivered()
    {
        using var cts = NewTestCts();
        await using var harness = new RabbitMqDelayedRedeliveryHarness(fixture);

        // A 2 s interval keeps the test short.
        DrTopology topology = harness.NewTopology("copy-edge", TimeSpan.FromSeconds(2));
        var scenario = new DrScenario { ShouldFail = static d => d.RedeliveryCount == 0 };
        var frame = new FrameProbe();
        await using DrBus bus = await harness.StartBusAsync(topology, scenario, FrameMaxOptions(frame), cts.Token);
        AssertFrameMaxNegotiated(frame);

        // The estimate of a copy is computed with the transport's own mapper and size estimate, from the properties
        // of the original publication (all identifiers below have the same length, so only the header differs).
        // n bad bytes re-encode to 3n bytes, so the estimate grows by 3 per byte: pick the largest n that keeps the
        // copy BoundaryMargin below the limit, then n + 4 (12 estimated bytes more) as the upper control.
        long baseEstimate = EstimateCopy(badBytes: 0);
        int goodBytes = (int)((frame.Negotiated - BoundaryMargin - baseEstimate) / 3);
        long boundaryEstimate = EstimateCopy(goodBytes);
        long overEstimate = EstimateCopy(goodBytes + 4);
        boundaryEstimate.Should().BeLessThanOrEqualTo(frame.Negotiated - BoundaryMargin);
        boundaryEstimate.Should().BeGreaterThan(frame.Negotiated - BoundaryMargin - 3);
        overEstimate.Should().BeGreaterThan(frame.Negotiated);
        output.WriteLine(string.Create(
            CultureInfo.InvariantCulture,
            $"frame_max={frame.Negotiated} base={baseEstimate} bad_bytes={goodBytes} " +
            $"boundary_estimate={boundaryEstimate} over_estimate={overEstimate}"));

        // The boundary copy: published, and it comes back with the counter 1; the connection survives it.
        await harness.PublishRawAsync(
            topology.SourceQueue, new DrPing("bnd-001", "k"), BlobHeaders(InvalidUtf8(goodBytes)), cts.Token);
        (await scenario.WaitForAsync(
                s => s.Successes.Any(d => d.Id == "bnd-001"), WaitLimit, cts.Token))
            .Should().BeTrue(because: "a copy just below the frame limit must be published and come back");
        DrDelivery boundary = scenario.Successes.Single(d => d.Id == "bnd-001");
        boundary.RedeliveryCount.Should().Be(1);

        // The prediction matches what the transport saw: the estimate rebuilt from the headers of the first (original)
        // delivery is the one computed before publishing.
        DrDelivery first = scenario.Deliveries.First(d => d.Id == "bnd-001");
        EstimateCopy(first.Headers).Should().Be(boundaryEstimate);

        // Upper control: one step above the limit is refused as too large.
        await harness.PublishRawAsync(
            topology.SourceQueue, new DrPing("ovr-001", "k"), BlobHeaders(InvalidUtf8(goodBytes + 4)), cts.Token);
        (await harness.WaitForCountAsync(topology.DeadLetterQueue, 1, WaitLimit, cts.Token)).Should().BeTrue(
            because: "a copy just above the frame limit must be dead-lettered");

        // A later message on the same endpoint is still redelivered: the publish connection was not closed.
        await harness.PublishRawAsync(topology.SourceQueue, new DrPing("nxt-001", "k"), headers: null, cts.Token);
        (await scenario.WaitForAsync(
                s => s.Successes.Any(d => d.Id == "nxt-001"), WaitLimit, cts.Token))
            .Should().BeTrue(because: "the endpoint must keep redelivering after the boundary copy");
        scenario.Successes.Single(d => d.Id == "nxt-001").RedeliveryCount.Should().Be(1);

        (await bus.WaitForMetricAsync(
                DelayedRedeliveryMetricsRecorder.Scheduled, 2, MetricLimit, cts.Token, level: 1))
            .Should().BeTrue(because: "the boundary copy and the later copy were both scheduled");
        (await bus.WaitForMetricAsync(
                DelayedRedeliveryMetricsRecorder.Failed, 1, MetricLimit, cts.Token, reason: "publish_error"))
            .Should().BeTrue();
        bus.Metrics.Count(DelayedRedeliveryMetricsRecorder.Failed, reason: "channel_closed").Should().Be(0);
        bus.Metrics.Count(DelayedRedeliveryMetricsRecorder.Failed, reason: "publish_error").Should().Be(1);
        bus.Metrics.Count(DelayedRedeliveryMetricsRecorder.Failed, reason: "timeout").Should().Be(0);
        (await harness.MessageCountAsync(topology.DeadLetterQueue, cts.Token)).Should().Be(1u);
    }

    [Fact]
    public async Task InterruptedChannelCreation_DoesNotBlockLaterRedelivery()
    {
        using var cts = NewTestCts();
        await using var harness = new RabbitMqDelayedRedeliveryHarness(fixture);

        DrTopology topology = harness.NewTopology("copy-interrupt", TimeSpan.FromSeconds(1));
        var scenario = new DrScenario { ShouldFail = static d => d.RedeliveryCount == 0 };
        var probe = new ChannelProbe();
        var options = new DrBusOptions
        {
            ConfirmTimeout = TimeSpan.FromSeconds(5),
            ConfigureAdapter = adapter =>
            {
                Func<CancellationToken, Task<IChannel>> original = adapter.CreateDelayedRedeliveryChannel;
                probe.Original = original;
                adapter.CreateDelayedRedeliveryChannel = async ct =>
                {
                    if (probe.TryTakeInterruption())
                    {
                        // The creation is cut short after 1 ms; a channel that did come into being is closed.
                        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
                        linked.CancelAfter(TimeSpan.FromMilliseconds(1));
                        IChannel created = await original(linked.Token);
                        await created.DisposeAsync();
                        throw new OperationCanceledException(linked.Token);
                    }

                    IChannel channel = await original(ct);
                    if (probe.ReferenceChannel > 0)
                    {
                        // Only channels created after the reference point characterize the consumed numbers.
                        probe.RecordLaterChannel(channel.ChannelNumber);
                    }
                    return channel;
                };
            },
        };
        await using DrBus bus = await harness.StartBusAsync(topology, scenario, options, cts.Token);

        // Reference point: the number of a channel created by an uninterrupted creation after the start.
        await using (IChannel reference = await probe.Original!(cts.Token))
        {
            probe.ReferenceChannel = reference.ChannelNumber;
        }

        probe.ArmInterruptions(2);

        await harness.PublishRawAsync(topology.SourceQueue, new DrPing("intr-01", "k"), headers: null, cts.Token);

        (await scenario.WaitForAsync(s => s.Successes.Count >= 1, WaitLimit, cts.Token)).Should().BeTrue(
            because: "the redelivery must recover once the interrupted creations are over");
        scenario.Successes.Should().ContainSingle().Which.RedeliveryCount.Should().Be(1);

        (await bus.WaitForMetricAsync(
                DelayedRedeliveryMetricsRecorder.Failed, 2, MetricLimit, cts.Token, reason: "channel_closed"))
            .Should().BeTrue(because: "each interrupted creation is an ambiguous failure of the stage");
        (await bus.WaitForMetricAsync(
                DelayedRedeliveryMetricsRecorder.Scheduled, 1, MetricLimit, cts.Token, level: 1))
            .Should().BeTrue();
        (await harness.MessageCountAsync(topology.DeadLetterQueue, cts.Token)).Should().Be(0u);

        // Characterization, not an assertion: channel numbers consumed by the interrupted creations.
        output.WriteLine(string.Create(
            CultureInfo.InvariantCulture,
            $"reference_channel={probe.ReferenceChannel} later_channel={probe.LaterChannel} " +
            $"consumed_by_interruptions={probe.LaterChannel - probe.ReferenceChannel - 1}"));
    }

    private static DrBusOptions FrameMaxOptions(FrameProbe probe) => new()
    {
        ConfigureAdapter = adapter =>
        {
            Func<ConnectionFactory, CancellationToken, Task<IConnection>> original = adapter.CreateConnection;
            adapter.CreateConnection = async (factory, ct) =>
            {
                factory.RequestedFrameMax = RequestedFrameMax;
                IConnection connection = await original(factory, ct);
                probe.Record(connection.FrameMax);
                return connection;
            };
        },
    };

    private static void AssertFrameMaxNegotiated(FrameProbe probe) =>
        probe.Negotiated.Should().Be(
            RequestedFrameMax, because: "the boundary arithmetic of these tests assumes the broker honours the request");

    private static Dictionary<string, object?> BlobHeaders(byte[] blob) =>
        new(StringComparer.Ordinal) { [BlobHeader] = blob };

    private static byte[] InvalidUtf8(int count) => Enumerable.Repeat((byte)0xFF, count).ToArray();

    // Runs the transport's own inbound mapping, copy header build, outbound mapping and size estimate for an original
    // publication that carries one blob header of badBytes invalid UTF-8 bytes (an empty blob when zero).
    private static long EstimateCopy(int badBytes)
    {
        var original = new BasicProperties
        {
            MessageId = "bnd-001",
            Type = nameof(DrPing),
            ContentType = "application/json",
            DeliveryMode = DeliveryModes.Persistent,
            Headers = new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                [RabbitMqDelayedRedeliveryHarness.OrderingKeyHeader] = "k",
                // Added by the client of the harness publisher (confirmation tracking) to every publication; it is
                // part of the delivered headers the copy is built from, so the estimate must count it.
                ["x-dotnet-pub-seq-no"] = 1L,
                [BlobHeader] = InvalidUtf8(badBytes),
            },
        };

        return EstimateCopy(new RabbitMqHeaderMapper().MapInbound(original));
    }

    // The same estimate for headers the consumer actually received.
    private static long EstimateCopy(IReadOnlyDictionary<string, string> inboundHeaders)
    {
        var mapper = new RabbitMqHeaderMapper();
        (Dictionary<string, string> copyHeaders, int deferrals) =
            DelayedRedeliveryCopyHeaders.Build(inboundHeaders, level: 1);
        (BasicProperties props, Dictionary<string, object?> amqpHeaders) =
            mapper.MapOutboundForDelayedRedelivery(copyHeaders, level: 1, deferrals);
        props.Headers = amqpHeaders;
        return DelayedRedeliveryHeaderSize.Estimate(props, amqpHeaders);
    }

    private static CancellationTokenSource NewTestCts()
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        cts.CancelAfter(TestTimeout);
        return cts;
    }

    // The frame_max the broker negotiated for the connections opened through the seam.
    private sealed class FrameProbe
    {
        private long _negotiated;

        public uint Negotiated => (uint)Interlocked.Read(ref _negotiated);

        public void Record(uint frameMax) => Interlocked.Exchange(ref _negotiated, frameMax);
    }

    // Shared state of the interrupted-channel-creation seam.
    private sealed class ChannelProbe
    {
        private int _interruptionsLeft;
        private long _laterChannel = -1;

        public Func<CancellationToken, Task<IChannel>>? Original { get; set; }

        public int ReferenceChannel { get; set; }

        public long LaterChannel => Interlocked.Read(ref _laterChannel);

        public void ArmInterruptions(int count) => Volatile.Write(ref _interruptionsLeft, count);

        public bool TryTakeInterruption()
        {
            while (true)
            {
                int left = Volatile.Read(ref _interruptionsLeft);
                if (left <= 0)
                {
                    return false;
                }

                if (Interlocked.CompareExchange(ref _interruptionsLeft, left - 1, left) == left)
                {
                    return true;
                }
            }
        }

        public void RecordLaterChannel(int channelNumber) =>
            Interlocked.CompareExchange(ref _laterChannel, channelNumber, -1);
    }
}
