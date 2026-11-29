using System.Diagnostics;
using System.Diagnostics.Metrics;
using AwesomeAssertions;
using BareWire.Abstractions.Observability;
using BareWire.DelayedRedelivery;
using BareWire.Observability;
using NSubstitute;

namespace BareWire.UnitTests.Observability;

/// <summary>
/// Unit tests for the delayed redelivery members of <see cref="BareWireInstrumentation"/>: counters recorded via
/// <see cref="MeterListener"/>, attributes set on the <c>delayed_redelivery</c> span, and the zero-allocation
/// guarantee when nobody listens.
/// </summary>
[Collection(ActivityListenerFixtureGroup.Name)]
public sealed class BareWireInstrumentationTests : IDisposable
{
    private readonly Meter _meter = new("BareWire.UnitTests.DelayedRedelivery");
    private readonly Meter _unlistenedMeter = new("BareWire.UnitTests.DelayedRedelivery.Unlistened");
    private readonly BareWireMetrics _metrics;
    private readonly BareWireMetrics _unlistenedMetrics;
    private readonly IBareWireInstrumentation _instrumentation;
    private readonly IBareWireInstrumentation _unlistened;
    private readonly MeterListener _meterListener = new();
    private readonly ActivitySource _source = new("BareWire");
    private readonly ActivityListener _activityListener;
    private readonly List<(string Name, long Value, KeyValuePair<string, object?>[] Tags)> _measurements = [];

    public BareWireInstrumentationTests()
    {
        var factory = Substitute.For<IMeterFactory>();
        factory.Create(Arg.Any<MeterOptions>()).Returns(_meter);
        _metrics = new BareWireMetrics(factory);
        _instrumentation = new BareWireInstrumentation(_metrics);

        var unlistenedFactory = Substitute.For<IMeterFactory>();
        unlistenedFactory.Create(Arg.Any<MeterOptions>()).Returns(_unlistenedMeter);
        _unlistenedMetrics = new BareWireMetrics(unlistenedFactory);
        _unlistened = new BareWireInstrumentation(_unlistenedMetrics);

        _meterListener.InstrumentPublished = (instrument, listener) =>
        {
            if (ReferenceEquals(instrument.Meter, _meter))
            {
                listener.EnableMeasurementEvents(instrument);
            }
        };
        _meterListener.SetMeasurementEventCallback<long>((instrument, value, tags, _) =>
        {
            lock (_measurements)
            {
                _measurements.Add((instrument.Name, value, tags.ToArray()));
            }
        });
        _meterListener.Start();

        _activityListener = new ActivityListener
        {
            ShouldListenTo = s => s.Name == "BareWire",
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
        };
        ActivitySource.AddActivityListener(_activityListener);
    }

    public void Dispose()
    {
        Activity.Current = null;
        _meterListener.Dispose();
        _activityListener.Dispose();
        _source.Dispose();
        _metrics.Dispose();
        _unlistenedMetrics.Dispose();
        _meter.Dispose();
        _unlistenedMeter.Dispose();
    }

    // ── Counters ──────────────────────────────────────────────────────────────

    [Fact]
    public void RecordDelayedRedelivery_WithListener_IncrementsScheduledCounterWithEndpointMessageTypeLevelAndErrorTypeTags()
    {
        _instrumentation.RecordDelayedRedelivery("orders", "OrderCreated", 2, "TimeoutException");

        var m = _measurements.Should().ContainSingle(x => x.Name == "barewire.messages.redelivery_scheduled").Subject;
        m.Value.Should().Be(1);
        m.Tags.Should().Contain(new KeyValuePair<string, object?>("endpoint", "orders"))
            .And.Contain(new KeyValuePair<string, object?>("message_type", "OrderCreated"))
            .And.Contain(new KeyValuePair<string, object?>("level", 2))
            .And.Contain(new KeyValuePair<string, object?>("error_type", "TimeoutException"));
        m.Tags.Select(t => t.Key).Should().BeEquivalentTo(["endpoint", "message_type", "level", "error_type"]);
    }

    [Fact]
    public void RecordDelayedRedeliveryExhausted_WithListener_IncrementsExhaustedCounterWithErrorTypeTag()
    {
        _instrumentation.RecordDelayedRedeliveryExhausted("orders", "OrderCreated", "InvalidOperationException");

        var m = _measurements.Should().ContainSingle(x => x.Name == "barewire.messages.redelivery_exhausted").Subject;
        m.Value.Should().Be(1);
        m.Tags.Should().Contain(new KeyValuePair<string, object?>("endpoint", "orders"))
            .And.Contain(new KeyValuePair<string, object?>("message_type", "OrderCreated"))
            .And.Contain(new KeyValuePair<string, object?>("error_type", "InvalidOperationException"));
        m.Tags.Select(t => t.Key).Should().BeEquivalentTo(["endpoint", "message_type", "error_type"]);
    }

    [Theory]
    [InlineData("confirm_nack")]
    [InlineData("returned")]
    [InlineData("timeout")]
    [InlineData("channel_closed")]
    [InlineData("publish_error")]
    [InlineData("capacity_wait_cancelled")]
    public void RecordDelayedRedeliveryFailed_WithListener_IncrementsFailedCounterWithReasonTag(string reason)
    {
        _instrumentation.RecordDelayedRedeliveryFailed("orders", reason);

        var m = _measurements.Should().ContainSingle(x => x.Name == "barewire.messages.redelivery_failed").Subject;
        m.Value.Should().Be(1);
        m.Tags.Should().Contain(new KeyValuePair<string, object?>("endpoint", "orders"))
            .And.Contain(new KeyValuePair<string, object?>("reason", reason));
        m.Tags.Select(t => t.Key).Should().BeEquivalentTo(["endpoint", "reason"]);
    }

    [Fact]
    public void RecordDelayedRedeliveryDeferred_WithListener_IncrementsDeferredCounterWithReasonTag()
    {
        _instrumentation.RecordDelayedRedeliveryDeferred("orders", "inbox_claim_active");

        var m = _measurements.Should().ContainSingle(x => x.Name == "barewire.messages.redelivery_deferred").Subject;
        m.Value.Should().Be(1);
        m.Tags.Should().Contain(new KeyValuePair<string, object?>("endpoint", "orders"))
            .And.Contain(new KeyValuePair<string, object?>("reason", "inbox_claim_active"));
        m.Tags.Select(t => t.Key).Should().BeEquivalentTo(["endpoint", "reason"]);
    }

    [Fact]
    public void RecordDelayedRedelivery_LevelAboveBoxedCache_RecordsLevelTag()
    {
        _instrumentation.RecordDelayedRedelivery("orders", "OrderCreated", 21, "TimeoutException");

        var m = _measurements.Should().ContainSingle(x => x.Name == "barewire.messages.redelivery_scheduled").Subject;
        m.Tags.Should().Contain(new KeyValuePair<string, object?>("level", 21));
    }

    // ── Span attributes ───────────────────────────────────────────────────────

    [Fact]
    public void RecordDelayedRedelivery_InsideDelayedRedeliverySpan_SetsOutcomeAndErrorTypeAttributes()
    {
        using Activity? span = _source.StartActivity("delayed_redelivery", ActivityKind.Internal);
        span.Should().NotBeNull();
        span!.TagObjects.Should().BeEmpty();

        _instrumentation.RecordDelayedRedelivery("orders", "OrderCreated", 1, "TimeoutException");

        span.GetTagItem("barewire.redelivery.outcome").Should().Be("scheduled");
        span.GetTagItem("error.type").Should().Be("TimeoutException");
        span.TagObjects.Select(t => t.Key)
            .Should().BeEquivalentTo(["barewire.redelivery.outcome", "error.type"]);
    }

    [Fact]
    public void RecordDelayedRedeliveryExhausted_InsideDelayedRedeliverySpan_SetsOutcomeAndErrorTypeAttributes()
    {
        using Activity? span = _source.StartActivity("delayed_redelivery", ActivityKind.Internal);
        span.Should().NotBeNull();
        span!.TagObjects.Should().BeEmpty();

        _instrumentation.RecordDelayedRedeliveryExhausted("orders", "OrderCreated", "InvalidOperationException");

        span.GetTagItem("barewire.redelivery.outcome").Should().Be("exhausted");
        span.GetTagItem("error.type").Should().Be("InvalidOperationException");
        span.TagObjects.Select(t => t.Key)
            .Should().BeEquivalentTo(["barewire.redelivery.outcome", "error.type"]);
    }

    [Fact]
    public void RecordDelayedRedeliveryFailed_InsideDelayedRedeliverySpan_SetsOutcomeAndReasonAttributes()
    {
        using Activity? span = _source.StartActivity("delayed_redelivery", ActivityKind.Internal);
        span.Should().NotBeNull();
        span!.TagObjects.Should().BeEmpty();

        _instrumentation.RecordDelayedRedeliveryFailed("orders", "timeout");

        span.GetTagItem("barewire.redelivery.outcome").Should().Be("failed");
        span.GetTagItem("barewire.redelivery.reason").Should().Be("timeout");
        span.TagObjects.Select(t => t.Key)
            .Should().BeEquivalentTo(["barewire.redelivery.outcome", "barewire.redelivery.reason"]);
    }

    [Fact]
    public void RecordDelayedRedeliveryDeferred_InsideDelayedRedeliverySpan_SetsOutcomeAndReasonAttributes()
    {
        using Activity? span = _source.StartActivity("delayed_redelivery", ActivityKind.Internal);
        span.Should().NotBeNull();
        span!.TagObjects.Should().BeEmpty();

        _instrumentation.RecordDelayedRedeliveryDeferred("orders", "inbox_claim_active");

        span.GetTagItem("barewire.redelivery.outcome").Should().Be("deferred");
        span.GetTagItem("barewire.redelivery.reason").Should().Be("inbox_claim_active");
        span.TagObjects.Select(t => t.Key)
            .Should().BeEquivalentTo(["barewire.redelivery.outcome", "barewire.redelivery.reason"]);
    }

    [Fact]
    public void RecordDelayedRedelivery_InsideOtherSpan_DoesNotTagSpan()
    {
        using Activity? span = _source.StartActivity("something_else", ActivityKind.Internal);
        span.Should().NotBeNull();

        _instrumentation.RecordDelayedRedelivery("orders", "OrderCreated", 1, "TimeoutException");

        span!.GetTagItem("barewire.redelivery.outcome").Should().BeNull();
    }

    [Fact]
    public void RecordDelayedRedelivery_InsideNonInternalDelayedRedeliverySpan_DoesNotTagSpan()
    {
        using Activity? span = _source.StartActivity("delayed_redelivery", ActivityKind.Consumer);
        span.Should().NotBeNull();

        _instrumentation.RecordDelayedRedelivery("orders", "OrderCreated", 1, "TimeoutException");

        span!.GetTagItem("barewire.redelivery.outcome").Should().BeNull();
    }

    // ── Constants ─────────────────────────────────────────────────────────────

    [Fact]
    public void DelayedRedeliverySpanAttributes_Constants_MatchCoreStageSpan()
    {
        DelayedRedeliverySpanAttributes.SourceName.Should().Be(DelayedRedeliveryTelemetry.SourceName);
        DelayedRedeliverySpanAttributes.ActivityName.Should().Be(DelayedRedeliveryTelemetry.ActivityName);
    }

    // ── Allocations ───────────────────────────────────────────────────────────

    [Fact]
    public void RecordDelayedRedelivery_WithoutListeners_AllocatesNothing()
    {
        Activity.Current = null;
        Activity.Current.Should().BeNull();

        for (int i = 0; i < 100; i++)
        {
            Exercise(_unlistened);
        }

        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 1000; i++)
        {
            Exercise(_unlistened);
        }

        long after = GC.GetAllocatedBytesForCurrentThread();

        (after - before).Should().Be(0);
    }

    private static void Exercise(IBareWireInstrumentation instrumentation)
    {
        instrumentation.RecordDelayedRedelivery("orders", "OrderCreated", 2, "TimeoutException");
        instrumentation.RecordDelayedRedelivery("orders", "OrderCreated", 21, "TimeoutException");
        instrumentation.RecordDelayedRedeliveryExhausted("orders", "OrderCreated", "TimeoutException");
        instrumentation.RecordDelayedRedeliveryFailed("orders", "timeout");
        instrumentation.RecordDelayedRedeliveryDeferred("orders", "inbox_claim_active");
    }
}
