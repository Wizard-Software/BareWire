using System.Text;
using AwesomeAssertions;
using BareWire.Abstractions.Transport;
using BareWire.Transport.RabbitMQ;
using NSubstitute;
using RabbitMQ.Client;

namespace BareWire.UnitTests.Transport.RabbitMq;

/// <summary>
/// Guards the inbound trust boundary of the two delayed redelivery counter headers: they are accepted from the
/// wire (exact letter case, bounded length, regardless of <c>IgnoreUnmappedHeaders</c>) while every other
/// reserved <c>BW-</c> header, including <c>BW-Redelivered</c>, is still dropped.
/// </summary>
public sealed class RabbitMqHeaderMapperDelayedRedeliveryTests
{
    // ── Helpers ───────────────────────────────────────────────────────────────

    private static IReadOnlyBasicProperties CreateProperties(IDictionary<string, object?>? headers = null)
    {
        var props = Substitute.For<IReadOnlyBasicProperties>();
        props.MessageId.Returns(string.Empty);
        props.CorrelationId.Returns(string.Empty);
        props.ContentType.Returns(string.Empty);
        props.Type.Returns(string.Empty);
        props.Headers.Returns(headers);
        return props;
    }

    private static Dictionary<string, string> MapInbound(string header, object value) =>
        new RabbitMqHeaderMapper().MapInbound(CreateProperties(new Dictionary<string, object?> { [header] = value }));

    // ── MapInbound — acceptance ───────────────────────────────────────────────

    [Theory]
    [InlineData(DelayedRedeliveryHeaders.Count)]
    [InlineData(DelayedRedeliveryHeaders.Deferrals)]
    public void MapInbound_CounterHeaderAsString_IsKept(string header)
    {
        Dictionary<string, string> result = MapInbound(header, "3");

        result.Should().ContainKey(header).WhoseValue.Should().Be("3");
    }

    [Theory]
    [InlineData(DelayedRedeliveryHeaders.Count)]
    [InlineData(DelayedRedeliveryHeaders.Deferrals)]
    public void MapInbound_CounterHeaderAsBytes_IsDecoded(string header)
    {
        Dictionary<string, string> result = MapInbound(header, Encoding.ASCII.GetBytes("2"));

        result.Should().ContainKey(header).WhoseValue.Should().Be("2");
    }

    [Theory]
    [InlineData("bw-delayedredeliverycount")]
    [InlineData("BW-DELAYEDREDELIVERYDEFERRALS")]
    public void MapInbound_CounterHeaderLetterCaseVariant_IsDropped(string header)
    {
        Dictionary<string, string> result = MapInbound(header, "3");

        result.Keys.Should().NotContain(k => k.StartsWith("bw-", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void MapInbound_CounterHeaderWithIgnoreUnmapped_IsKept()
    {
        var config = new RabbitMqHeaderMappingConfigurator();
        config.IgnoreUnmappedHeaders();
        var sut = new RabbitMqHeaderMapper(config);
        var headers = new Dictionary<string, object?>
        {
            [DelayedRedeliveryHeaders.Count] = "1",
            [DelayedRedeliveryHeaders.Deferrals] = "2",
            ["x-custom"] = "v",
        };

        Dictionary<string, string> result = sut.MapInbound(CreateProperties(headers));

        result.Should().ContainKey(DelayedRedeliveryHeaders.Count).WhoseValue.Should().Be("1");
        result.Should().ContainKey(DelayedRedeliveryHeaders.Deferrals).WhoseValue.Should().Be("2");
        result.Should().NotContainKey("x-custom");
    }

    // ── MapInbound — rejection ────────────────────────────────────────────────

    [Theory]
    [InlineData("BW-Forged")]
    [InlineData("BW-Redelivered")]
    [InlineData("BW-DelayedRedeliveryCountX")]
    public void MapInbound_OtherReservedHeader_IsStillDropped(string header)
    {
        Dictionary<string, string> result = MapInbound(header, "1");

        result.Should().NotContainKey(header);
    }

    [Theory]
    [InlineData(DelayedRedeliveryHeaders.Count, "string")]
    [InlineData(DelayedRedeliveryHeaders.Deferrals, "string")]
    [InlineData(DelayedRedeliveryHeaders.Count, "bytes")]
    [InlineData(DelayedRedeliveryHeaders.Deferrals, "bytes")]
    public void MapInbound_CounterValueLongerThanLimit_IsDropped(string header, string kind)
    {
        object value = kind == "string" ? "12345678901" : Encoding.ASCII.GetBytes("12345678901");

        Dictionary<string, string> result = MapInbound(header, value);

        result.Should().NotContainKey(header);
    }

    [Theory]
    [InlineData(DelayedRedeliveryHeaders.Count)]
    [InlineData(DelayedRedeliveryHeaders.Deferrals)]
    public void MapInbound_CounterValueAtLimit_IsKept(string header)
    {
        Dictionary<string, string> result = MapInbound(header, "4294967295");

        result.Should().ContainKey(header).WhoseValue.Should().Be("4294967295");
    }

    [Fact]
    public void MapInbound_NonDigitCounterValueWithinLimit_IsPassedUnchanged()
    {
        Dictionary<string, string> result = MapInbound(DelayedRedeliveryHeaders.Count, "abc");

        result.Should().ContainKey(DelayedRedeliveryHeaders.Count).WhoseValue.Should().Be("abc");
    }

    // ── MapInbound — allocation-free decoding of small values ─────────────────

    [Fact]
    public void MapInbound_SmallCounterValueAsBytes_ReturnsCachedInstance()
    {
        string first = MapInbound(DelayedRedeliveryHeaders.Count, Encoding.ASCII.GetBytes("7"))
            [DelayedRedeliveryHeaders.Count];
        string second = MapInbound(DelayedRedeliveryHeaders.Count, Encoding.ASCII.GetBytes("7"))
            [DelayedRedeliveryHeaders.Count];

        ReferenceEquals(first, second).Should().BeTrue();
        ReferenceEquals(first, RabbitMqHeaderMapper.CounterHeaderValue(7)).Should().BeTrue();
    }

    [Theory]
    [InlineData(0, "0")]
    [InlineData(99, "99")]
    public void CounterHeaderValue_SmallValue_ReturnsSameInstance(int count, string expected)
    {
        object first = RabbitMqHeaderMapper.CounterHeaderValue(count);
        object second = RabbitMqHeaderMapper.CounterHeaderValue(count);

        ReferenceEquals(first, second).Should().BeTrue();
        first.Should().Be(expected);
    }

    [Theory]
    [InlineData(100, "100")]
    [InlineData(int.MaxValue, "2147483647")]
    public void CounterHeaderValue_LargeValue_FormatsInvariant(int count, string expected)
    {
        object value = RabbitMqHeaderMapper.CounterHeaderValue(count);

        value.Should().Be(expected);
    }

    [Fact]
    public void CounterHeaderValue_NegativeValue_Throws()
    {
        Action act = () => RabbitMqHeaderMapper.CounterHeaderValue(-1);

        act.Should().Throw<ArgumentOutOfRangeException>();
    }

    // ── MapOutbound — the transport never forwards the reserved names ─────────

    [Theory]
    [InlineData("BW-DelayedRedeliveryCount")]
    [InlineData("BW-DelayedRedeliveryDeferrals")]
    [InlineData("BW-Redelivered")]
    [InlineData("bw-delayedredeliverycount")]
    [InlineData("BW-DELAYEDREDELIVERYDEFERRALS")]
    [InlineData("bw-redelivered")]
    public void MapOutbound_CounterAndRedeliveredHeaders_AreNotSent(string header)
    {
        var headers = new Dictionary<string, string> { [header] = "1", ["x-ordinary"] = "v" };

        (BasicProperties _, Dictionary<string, object?> amqpHeaders) = new RabbitMqHeaderMapper().MapOutbound(headers);

        amqpHeaders.Should().ContainKey("x-ordinary");
        amqpHeaders.Keys.Should().NotContain(k => k.StartsWith("bw-", StringComparison.OrdinalIgnoreCase));
    }

    // ── MapInbound — non-string wire values ───────────────────────────────────

    [Fact]
    public void MapInbound_CounterHeaderAsInteger_IsFormattedAndCached()
    {
        string first = MapInbound(DelayedRedeliveryHeaders.Count, 5)[DelayedRedeliveryHeaders.Count];
        string second = MapInbound(DelayedRedeliveryHeaders.Count, 5)[DelayedRedeliveryHeaders.Count];

        first.Should().Be("5");
        ReferenceEquals(first, second).Should().BeTrue();
        ReferenceEquals(first, RabbitMqHeaderMapper.CounterHeaderValue(5)).Should().BeTrue();
    }

    [Fact]
    public void MapInbound_CounterHeaderAsLongerThanLimitInteger_IsDropped()
    {
        Dictionary<string, string> result = MapInbound(DelayedRedeliveryHeaders.Count, 12345678901L);

        result.Should().NotContainKey(DelayedRedeliveryHeaders.Count);
    }

    [Fact]
    public void MapInbound_CounterHeaderAsIntegerWithinLimitOutsideCache_IsFormatted()
    {
        Dictionary<string, string> result = MapInbound(DelayedRedeliveryHeaders.Count, 1234L);

        result.Should().ContainKey(DelayedRedeliveryHeaders.Count).WhoseValue.Should().Be("1234");
    }

    [Theory]
    [InlineData("list")]
    [InlineData("bool")]
    public void MapInbound_CounterHeaderOfUnsupportedType_IsDropped(string kind)
    {
        // A bool formats to "True", which fits the length limit, and is not ISpanFormattable.
        object value = kind == "list" ? new List<object> { "1" } : true;

        Dictionary<string, string> result = MapInbound(DelayedRedeliveryHeaders.Count, value);

        result.Should().NotContainKey(DelayedRedeliveryHeaders.Count);
    }

    [Theory]
    [InlineData("07", "string")]
    [InlineData("07", "bytes")]
    [InlineData("00", "bytes")]
    public void MapInbound_CounterValueWithLeadingZero_IsPassedVerbatim(string text, string kind)
    {
        object value = kind == "string" ? text : Encoding.ASCII.GetBytes(text);

        Dictionary<string, string> result = MapInbound(DelayedRedeliveryHeaders.Count, value);

        result.Should().ContainKey(DelayedRedeliveryHeaders.Count).WhoseValue.Should().Be(text);
    }

    [Fact]
    public void MapInbound_CounterValueAsBytesOutsideCache_IsDecodedToNewInstance()
    {
        string first = MapInbound(DelayedRedeliveryHeaders.Count, Encoding.ASCII.GetBytes("100"))
            [DelayedRedeliveryHeaders.Count];
        string second = MapInbound(DelayedRedeliveryHeaders.Count, Encoding.ASCII.GetBytes("100"))
            [DelayedRedeliveryHeaders.Count];

        first.Should().Be("100");
        second.Should().Be("100");
        first.Should().NotBeSameAs(second);
    }
}
