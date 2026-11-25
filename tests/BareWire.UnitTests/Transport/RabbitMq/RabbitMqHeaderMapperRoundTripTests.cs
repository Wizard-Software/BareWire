using System.Text;
using AwesomeAssertions;
using NSubstitute;
using RabbitMQ.Client;
using BareWire.Transport.RabbitMQ;
using Xunit;

namespace BareWire.UnitTests.Transport.RabbitMq;

/// <summary>
/// Characterization tests for the full header loop: wire → <c>MapInbound</c> → <c>MapOutbound</c> →
/// <c>MapInbound</c>. They freeze which headers survive, which are filtered and under which key or AMQP
/// property they land, per header category and per <c>IgnoreUnmappedHeaders</c> mode.
/// </summary>
public sealed class RabbitMqHeaderMapperRoundTripTests
{
    private const string Epoch = RabbitMqTransportAdapter.MappingEpochHeaderName;

    // ── Test data ─────────────────────────────────────────────────────────────

    public static TheoryData<string, bool> ForgedReservedHeaders { get; } = BuildForgedReservedHeaders();

    private static TheoryData<string, bool> BuildForgedReservedHeaders()
    {
        var data = new TheoryData<string, bool>();
        string[] names =
        [
            "BW-Forged", "bw-forged", "Bw-Forged",
            "bw-mappingepoch", "BW-MAPPINGEPOCH",
            "Bw-MessageType", "bw-messagetype",
        ];

        foreach (string name in names)
        {
            data.Add(name, false);
            data.Add(name, true);
        }

        return data;
    }

    // ── Helpers ───────────────────────────────────────────────────────────────

    // Wire-side AMQP delivery as the broker hands it to the consumer.
    private static IReadOnlyBasicProperties Wire(
        string? messageId = null,
        string? correlationId = null,
        string? contentType = null,
        string? type = null,
        string? replyTo = null,
        IDictionary<string, object?>? headers = null)
    {
        var props = Substitute.For<IReadOnlyBasicProperties>();
        props.MessageId.Returns(messageId ?? string.Empty);
        props.CorrelationId.Returns(correlationId ?? string.Empty);
        props.ContentType.Returns(contentType ?? string.Empty);
        props.Type.Returns(type ?? string.Empty);
        props.ReplyTo.Returns(replyTo ?? string.Empty);
        props.Headers.Returns(headers);
        return props;
    }

    private static RabbitMqHeaderMapper Mapper(
        bool ignoreUnmapped,
        Action<RabbitMqHeaderMappingConfigurator>? configure = null)
    {
        var config = new RabbitMqHeaderMappingConfigurator();
        config.IgnoreUnmappedHeaders(ignoreUnmapped);
        configure?.Invoke(config);
        return new RabbitMqHeaderMapper(config);
    }

    // Full loop: wire -> MapInbound -> MapOutbound -> (props + headers sent together) -> MapInbound.
    private static RoundTripResult RoundTrip(RabbitMqHeaderMapper sut, IReadOnlyBasicProperties wire)
    {
        Dictionary<string, string> first = sut.MapInbound(wire);
        (BasicProperties props, Dictionary<string, object?> headers) = sut.MapOutbound(first);
        props.Headers = headers;
        Dictionary<string, string> second = sut.MapInbound(props);
        return new RoundTripResult(first, props, headers, second);
    }

    private static byte[] Utf8(string value) => Encoding.UTF8.GetBytes(value);

    private sealed record RoundTripResult(
        Dictionary<string, string> FirstInbound,
        BasicProperties OutboundProps,
        Dictionary<string, object?> OutboundHeaders,
        Dictionary<string, string> SecondInbound);

    // ── message-id / correlation-id / content-type / reply-to ────────────────

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RoundTrip_MessageId_SurvivesAsAmqpProperty(bool ignoreUnmapped)
    {
        RoundTripResult rt = RoundTrip(Mapper(ignoreUnmapped), Wire(messageId: "msg-1"));

        rt.FirstInbound["message-id"].Should().Be("msg-1");
        rt.OutboundProps.MessageId.Should().Be("msg-1");
        rt.OutboundHeaders.Should().NotContainKey("message-id");
        rt.SecondInbound["message-id"].Should().Be("msg-1");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RoundTrip_DefaultCorrelationId_SurvivesAsAmqpProperty(bool ignoreUnmapped)
    {
        RoundTripResult rt = RoundTrip(Mapper(ignoreUnmapped), Wire(correlationId: "corr-1"));

        rt.FirstInbound["correlation-id"].Should().Be("corr-1");
        rt.OutboundProps.CorrelationId.Should().Be("corr-1");
        rt.OutboundHeaders.Should().NotContainKey("correlation-id");
        rt.SecondInbound["correlation-id"].Should().Be("corr-1");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RoundTrip_CustomCorrelationIdMapping_SurvivesInConfiguredHeader(bool ignoreUnmapped)
    {
        RabbitMqHeaderMapper sut = Mapper(ignoreUnmapped, cfg => cfg.MapCorrelationId("X-Correlation-ID"));
        IReadOnlyBasicProperties wire = Wire(
            headers: new Dictionary<string, object?> { ["X-Correlation-ID"] = Utf8("corr-9") });

        RoundTripResult rt = RoundTrip(sut, wire);

        rt.FirstInbound["correlation-id"].Should().Be("corr-9");
        rt.OutboundHeaders["X-Correlation-ID"].Should().Be("corr-9");
        rt.OutboundProps.CorrelationId.Should().BeNullOrEmpty();
        rt.SecondInbound["correlation-id"].Should().Be("corr-9");
    }

    [Fact]
    public void RoundTrip_CustomCorrelationSourceHeader_AlsoPassesThroughAsUnmappedWhenNotIgnored()
    {
        // The configured source header is not consumed by the mapping: with unmapped headers kept,
        // the raw key additionally travels as a plain passthrough header.
        RabbitMqHeaderMapper sut = Mapper(false, cfg => cfg.MapCorrelationId("X-Correlation-ID"));
        IReadOnlyBasicProperties wire = Wire(
            headers: new Dictionary<string, object?> { ["X-Correlation-ID"] = Utf8("corr-9") });

        RoundTripResult rt = RoundTrip(sut, wire);

        rt.FirstInbound["X-Correlation-ID"].Should().Be("corr-9");
        rt.SecondInbound["X-Correlation-ID"].Should().Be("corr-9");
    }

    [Fact]
    public void RoundTrip_CustomCorrelationSourceHeader_IsNotPassedThroughWhenIgnored()
    {
        RabbitMqHeaderMapper sut = Mapper(true, cfg => cfg.MapCorrelationId("X-Correlation-ID"));
        IReadOnlyBasicProperties wire = Wire(
            headers: new Dictionary<string, object?> { ["X-Correlation-ID"] = Utf8("corr-9") });

        RoundTripResult rt = RoundTrip(sut, wire);

        rt.FirstInbound.Should().NotContainKey("X-Correlation-ID");
        rt.FirstInbound["correlation-id"].Should().Be("corr-9");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RoundTrip_ContentTypeAndReplyTo_SurviveAsAmqpProperties(bool ignoreUnmapped)
    {
        RoundTripResult rt = RoundTrip(
            Mapper(ignoreUnmapped),
            Wire(contentType: "application/json", replyTo: "reply-queue"));

        rt.OutboundProps.ContentType.Should().Be("application/json");
        rt.OutboundProps.ReplyTo.Should().Be("reply-queue");
        rt.OutboundHeaders.Should().NotContainKey("content-type");
        rt.OutboundHeaders.Should().NotContainKey("ReplyTo");
        rt.SecondInbound["content-type"].Should().Be("application/json");
        rt.SecondInbound["ReplyTo"].Should().Be("reply-queue");
    }

    // ── BW-MessageType ───────────────────────────────────────────────────────

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RoundTrip_MessageTypeFromAmqpType_SurvivesAsAmqpTypeProperty(bool ignoreUnmapped)
    {
        RoundTripResult rt = RoundTrip(Mapper(ignoreUnmapped), Wire(type: "OrderCreated"));

        rt.FirstInbound["BW-MessageType"].Should().Be("OrderCreated");
        rt.OutboundProps.Type.Should().Be("OrderCreated");
        rt.OutboundHeaders.Should().NotContainKey("BW-MessageType");
        rt.SecondInbound["BW-MessageType"].Should().Be("OrderCreated");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RoundTrip_CustomMessageTypeMapping_SurvivesInConfiguredHeader(bool ignoreUnmapped)
    {
        RabbitMqHeaderMapper sut = Mapper(ignoreUnmapped, cfg => cfg.MapMessageType("X-Message-Type"));
        IReadOnlyBasicProperties wire = Wire(
            headers: new Dictionary<string, object?> { ["X-Message-Type"] = Utf8("OrderCreated") });

        RoundTripResult rt = RoundTrip(sut, wire);

        rt.FirstInbound["BW-MessageType"].Should().Be("OrderCreated");
        rt.OutboundHeaders["X-Message-Type"].Should().Be("OrderCreated");
        rt.OutboundProps.Type.Should().BeNullOrEmpty();
        rt.SecondInbound["BW-MessageType"].Should().Be("OrderCreated");
    }

    [Fact]
    public void RoundTrip_CustomMessageTypeSourceHeader_AlsoPassesThroughAsUnmappedWhenNotIgnored()
    {
        RabbitMqHeaderMapper sut = Mapper(false, cfg => cfg.MapMessageType("X-Message-Type"));
        IReadOnlyBasicProperties wire = Wire(
            headers: new Dictionary<string, object?> { ["X-Message-Type"] = Utf8("OrderCreated") });

        RoundTripResult rt = RoundTrip(sut, wire);

        rt.FirstInbound["X-Message-Type"].Should().Be("OrderCreated");
        rt.SecondInbound["X-Message-Type"].Should().Be("OrderCreated");
    }

    [Fact]
    public void RoundTrip_RawBwMessageTypeWithEmptyAmqpType_IsPromotedToAmqpTypeWhenNotIgnored()
    {
        IReadOnlyBasicProperties wire = Wire(
            headers: new Dictionary<string, object?> { ["BW-MessageType"] = Utf8("OrderShipped") });

        RoundTripResult rt = RoundTrip(Mapper(false), wire);

        rt.FirstInbound["BW-MessageType"].Should().Be("OrderShipped");
        rt.OutboundProps.Type.Should().Be("OrderShipped");
        rt.OutboundHeaders.Should().NotContainKey("BW-MessageType");
        rt.SecondInbound["BW-MessageType"].Should().Be("OrderShipped");
    }

    [Fact]
    public void RoundTrip_RawBwMessageTypeWithEmptyAmqpType_IsDroppedWhenIgnored()
    {
        IReadOnlyBasicProperties wire = Wire(
            headers: new Dictionary<string, object?> { ["BW-MessageType"] = Utf8("OrderShipped") });

        RoundTripResult rt = RoundTrip(Mapper(true), wire);

        rt.FirstInbound.Should().NotContainKey("BW-MessageType");
        rt.OutboundHeaders.Should().NotContainKey("BW-MessageType");
        rt.OutboundProps.Type.Should().BeNull();
        rt.SecondInbound.Should().NotContainKey("BW-MessageType");
    }

    [Theory]
    [InlineData("BW-MessageType", false)]
    [InlineData("BW-MessageType", true)]
    [InlineData("Bw-MessageType", false)]
    [InlineData("Bw-MessageType", true)]
    [InlineData("bw-messagetype", false)]
    [InlineData("bw-messagetype", true)]
    public void RoundTrip_NonEmptyAmqpType_WinsOverForgedRawMessageTypeHeader(string rawKey, bool ignoreUnmapped)
    {
        IReadOnlyBasicProperties wire = Wire(
            type: "OrderCreated",
            headers: new Dictionary<string, object?> { [rawKey] = Utf8("Forged") });

        RoundTripResult rt = RoundTrip(Mapper(ignoreUnmapped), wire);

        rt.FirstInbound["BW-MessageType"].Should().Be("OrderCreated");
        rt.OutboundProps.Type.Should().Be("OrderCreated");
        rt.SecondInbound["BW-MessageType"].Should().Be("OrderCreated");
        rt.FirstInbound.Values.Should().NotContain("Forged");
        rt.OutboundHeaders.Values.Should().NotContain("Forged");
        rt.SecondInbound.Values.Should().NotContain("Forged");
    }

    // ── Trace context ────────────────────────────────────────────────────────

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RoundTrip_TraceContextHeaders_SurviveOneToOne(bool ignoreUnmapped)
    {
        var wireHeaders = new Dictionary<string, object?>
        {
            ["traceparent"] = Utf8("00-0af7651916cd43dd8448eb211c80319c-b7ad6b7169203331-01"),
            ["tracestate"] = Utf8("vendor=value"),
            ["baggage"] = Utf8("userId=alice"),
            ["MT-Activity-Id"] = Utf8("00-1111111111111111111111111111111a-2222222222222222-01"),
        };

        RoundTripResult rt = RoundTrip(Mapper(ignoreUnmapped), Wire(headers: wireHeaders));

        foreach ((string key, object? value) in wireHeaders)
        {
            string expected = Encoding.UTF8.GetString((byte[])value!);
            rt.FirstInbound[key].Should().Be(expected);
            rt.OutboundHeaders[key].Should().Be(expected);
            rt.SecondInbound[key].Should().Be(expected);
        }
    }

    // ── Unmapped headers ─────────────────────────────────────────────────────

    [Fact]
    public void RoundTrip_UnmappedHeader_PassesThroughWhenNotIgnored()
    {
        IReadOnlyBasicProperties wire = Wire(
            headers: new Dictionary<string, object?> { ["X-Tenant"] = Utf8("t-1") });

        RoundTripResult rt = RoundTrip(Mapper(false), wire);

        rt.FirstInbound["X-Tenant"].Should().Be("t-1");
        rt.OutboundHeaders["X-Tenant"].Should().Be("t-1");
        rt.SecondInbound["X-Tenant"].Should().Be("t-1");
    }

    [Fact]
    public void RoundTrip_UnmappedHeader_IsDroppedWhenIgnored()
    {
        IReadOnlyBasicProperties wire = Wire(
            headers: new Dictionary<string, object?> { ["X-Tenant"] = Utf8("t-1") });

        RoundTripResult rt = RoundTrip(Mapper(true), wire);

        rt.FirstInbound.Should().NotContainKey("X-Tenant");
        rt.OutboundHeaders.Should().NotContainKey("X-Tenant");
        rt.SecondInbound.Should().NotContainKey("X-Tenant");
    }

    [Fact]
    public void MapOutbound_UnmappedHeaderWhenIgnored_IsNotSentOnTheWire()
    {
        RabbitMqHeaderMapper sut = Mapper(true);

        (_, Dictionary<string, object?> headers) =
            sut.MapOutbound(new Dictionary<string, string> { ["X-Tenant"] = "t-1" });

        headers.Should().NotContainKey("X-Tenant");
    }

    // ── Reserved BW-* filter ─────────────────────────────────────────────────

    [Theory]
    [MemberData(nameof(ForgedReservedHeaders))]
    public void RoundTrip_ForgedReservedBwHeader_IsDroppedAndNeverReturnsToTheWire(string forged, bool ignoreUnmapped)
    {
        IReadOnlyBasicProperties wire = Wire(
            messageId: "msg-1",
            headers: new Dictionary<string, object?> { [forged] = Utf8("forged-value") });

        RoundTripResult rt = RoundTrip(Mapper(ignoreUnmapped), wire);

        rt.FirstInbound.Keys.Should().NotContain(k => string.Equals(k, forged, StringComparison.OrdinalIgnoreCase));
        rt.OutboundHeaders.Keys.Should().NotContain(k => string.Equals(k, forged, StringComparison.OrdinalIgnoreCase));
        rt.SecondInbound.Keys.Should().NotContain(k => string.Equals(k, forged, StringComparison.OrdinalIgnoreCase));
        rt.OutboundProps.Type.Should().BeNull();
        rt.SecondInbound["message-id"].Should().Be("msg-1");
    }

    [Theory]
    [MemberData(nameof(ForgedReservedHeaders))]
    public void MapOutbound_ForgedReservedBwHeaderFromApplication_IsNotSentOnTheWire(string forged, bool ignoreUnmapped)
    {
        RabbitMqHeaderMapper sut = Mapper(ignoreUnmapped);

        (BasicProperties props, Dictionary<string, object?> headers) =
            sut.MapOutbound(new Dictionary<string, string> { [forged] = "forged-value" });

        headers.Keys.Should().NotContain(k => string.Equals(k, forged, StringComparison.OrdinalIgnoreCase));
        props.Type.Should().BeNull();
    }

    [Fact]
    public void RoundTrip_TransportMappingEpochHeader_IsAcceptedInboundButNotForwardedOutboundWhenNotIgnored()
    {
        // The epoch is stamped by the transport onto the AMQP headers, but inbound it is accepted by exact
        // name alone and is therefore unauthenticated: any publisher can forge it. The effect is limited to
        // re-mapping diagnostics. It is never forwarded by MapOutbound; only the transport stamps it. The
        // redelivery counter exception builds on this baseline.
        IReadOnlyBasicProperties wire = Wire(
            headers: new Dictionary<string, object?> { [Epoch] = 42L });

        RoundTripResult rt = RoundTrip(Mapper(false), wire);

        rt.FirstInbound[Epoch].Should().Be("42");
        rt.OutboundHeaders.Should().NotContainKey(Epoch);
        rt.SecondInbound.Should().NotContainKey(Epoch);
    }

    [Fact]
    public void RoundTrip_TransportMappingEpochHeader_IsDroppedInboundWhenIgnored()
    {
        // Current behaviour: the epoch exception does not bypass IgnoreUnmappedHeaders, so in whitelist mode
        // the epoch never reaches the message headers. Frozen here so a later change is a visible decision.
        IReadOnlyBasicProperties wire = Wire(
            headers: new Dictionary<string, object?> { [Epoch] = 42L });

        RoundTripResult rt = RoundTrip(Mapper(true), wire);

        rt.FirstInbound.Should().NotContainKey(Epoch);
        rt.OutboundHeaders.Should().NotContainKey(Epoch);
        rt.SecondInbound.Should().NotContainKey(Epoch);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RoundTrip_IdentityMappedBwHeader_SurvivesFullLoop(bool ignoreUnmapped)
    {
        RabbitMqHeaderMapper sut = Mapper(ignoreUnmapped, cfg => cfg.MapHeader("BW-TenantId", "BW-TenantId"));
        IReadOnlyBasicProperties wire = Wire(
            headers: new Dictionary<string, object?> { ["BW-TenantId"] = Utf8("tenant-7") });

        RoundTripResult rt = RoundTrip(sut, wire);

        rt.FirstInbound["BW-TenantId"].Should().Be("tenant-7");
        rt.OutboundHeaders["BW-TenantId"].Should().Be("tenant-7");
        rt.SecondInbound["BW-TenantId"].Should().Be("tenant-7");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RoundTrip_IdentityMappedBwHeaderWithDifferentWireCasing_IsNormalizedToMappedKey(bool ignoreUnmapped)
    {
        RabbitMqHeaderMapper sut = Mapper(ignoreUnmapped, cfg => cfg.MapHeader("BW-TenantId", "BW-TenantId"));
        IReadOnlyBasicProperties wire = Wire(
            headers: new Dictionary<string, object?> { ["bw-tenantid"] = Utf8("tenant-7") });

        RoundTripResult rt = RoundTrip(sut, wire);

        rt.FirstInbound["BW-TenantId"].Should().Be("tenant-7");
        rt.FirstInbound.Keys.Should().NotContain("bw-tenantid");
        rt.OutboundHeaders["BW-TenantId"].Should().Be("tenant-7");
        rt.SecondInbound["BW-TenantId"].Should().Be("tenant-7");
    }

    // ── Fixed point ──────────────────────────────────────────────────────────

    [Fact]
    public void RoundTrip_AllCategoriesWhenNotIgnored_SecondInboundEqualsFirstExceptTransportEpoch()
    {
        var wireHeaders = new Dictionary<string, object?>
        {
            ["traceparent"] = Utf8("00-0af7651916cd43dd8448eb211c80319c-b7ad6b7169203331-01"),
            ["tracestate"] = Utf8("vendor=value"),
            ["baggage"] = Utf8("userId=alice"),
            ["MT-Activity-Id"] = Utf8("00-1111111111111111111111111111111a-2222222222222222-01"),
            ["X-Tenant"] = Utf8("t-1"),
            ["BW-Forged"] = Utf8("forged-value"),
            [Epoch] = 42L,
        };
        IReadOnlyBasicProperties wire = Wire(
            messageId: "msg-1",
            correlationId: "corr-1",
            contentType: "application/json",
            type: "OrderCreated",
            replyTo: "reply-queue",
            headers: wireHeaders);

        RoundTripResult rt = RoundTrip(Mapper(false), wire);

        Dictionary<string, string> expected = rt.FirstInbound
            .Where(kv => kv.Key != Epoch)
            .ToDictionary(kv => kv.Key, kv => kv.Value);
        rt.FirstInbound.Should().ContainKey(Epoch);
        rt.FirstInbound.Should().NotContainKey("BW-Forged");
        rt.SecondInbound.Should().BeEquivalentTo(expected);
        rt.SecondInbound.Should().HaveCount(10);
    }
}
