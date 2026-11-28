using AwesomeAssertions;
using BareWire.Abstractions.Transport;
using BareWire.Transport.RabbitMQ.Internal;
using Xunit;

namespace BareWire.UnitTests.Transport.RabbitMq;

public sealed class DelayedRedeliveryCopyHeadersTests
{
    [Theory]
    [InlineData("x-death")]
    [InlineData("X-Death")]
    [InlineData("x-first-death-queue")]
    [InlineData("x-first-death-reason")]
    [InlineData("x-first-death-exchange")]
    [InlineData("x-last-death-queue")]
    [InlineData("x-delivery-count")]
    [InlineData("x-opt-delivery-time")]
    [InlineData("x-received-from")]
    [InlineData("CC")]
    [InlineData("bcc")]
    [InlineData("BW-RoutingKey")]
    [InlineData("BW-Exchange")]
    [InlineData("BW-ConsumerChannelId")]
    [InlineData("bw-redelivered")]
    [InlineData("BW-RedeliveryCount")]
    [InlineData("BW-MappingEpoch")]
    public void Build_BrokerOrTransportHeader_IsRemoved(string name)
    {
        var source = new Dictionary<string, string> { [name] = "v", ["tenant"] = "t1" };

        (Dictionary<string, string> headers, _) = DelayedRedeliveryCopyHeaders.Build(source, level: 1);

        headers.Should().NotContainKey(name);
        headers.Should().Contain("tenant", "t1");
    }

    [Fact]
    public void Build_CounterHeaders_AreNotCarriedOver()
    {
        var source = new Dictionary<string, string>
        {
            [DelayedRedeliveryHeaders.Count] = "1",
            [DelayedRedeliveryHeaders.Deferrals] = "4",
        };

        (Dictionary<string, string> headers, _) = DelayedRedeliveryCopyHeaders.Build(source, level: 2);

        headers.Should().BeEmpty();
    }

    [Fact]
    public void Build_NextLevel_ResetsDeferrals()
    {
        var source = new Dictionary<string, string>
        {
            [DelayedRedeliveryHeaders.Count] = "1",
            [DelayedRedeliveryHeaders.Deferrals] = "4",
        };

        DelayedRedeliveryCopyHeaders.Build(source, level: 2).Deferrals.Should().Be(0);
    }

    [Fact]
    public void Build_SameLevel_IncrementsDeferrals()
    {
        var source = new Dictionary<string, string>
        {
            [DelayedRedeliveryHeaders.Count] = "2",
            [DelayedRedeliveryHeaders.Deferrals] = "4",
        };

        DelayedRedeliveryCopyHeaders.Build(source, level: 2).Deferrals.Should().Be(5);
    }

    [Fact]
    public void Build_SameLevelWithoutDeferralsHeader_YieldsOne()
    {
        var source = new Dictionary<string, string> { [DelayedRedeliveryHeaders.Count] = "2" };

        DelayedRedeliveryCopyHeaders.Build(source, level: 2).Deferrals.Should().Be(1);
    }

    [Fact]
    public void Build_SameLevelAtIntMax_Saturates()
    {
        var source = new Dictionary<string, string>
        {
            [DelayedRedeliveryHeaders.Count] = "2",
            [DelayedRedeliveryHeaders.Deferrals] = int.MaxValue.ToString(System.Globalization.CultureInfo.InvariantCulture),
        };

        DelayedRedeliveryCopyHeaders.Build(source, level: 2).Deferrals.Should().Be(int.MaxValue);
    }

    [Theory]
    [InlineData("-3")]
    [InlineData("abc")]
    [InlineData(" 1")]
    [InlineData("+1")]
    [InlineData("")]
    public void Build_InvalidCounter_TreatedAsZero(string raw)
    {
        var source = new Dictionary<string, string>
        {
            [DelayedRedeliveryHeaders.Count] = raw,
            [DelayedRedeliveryHeaders.Deferrals] = "4",
        };

        DelayedRedeliveryCopyHeaders.Build(source, level: 1).Deferrals.Should().Be(0);
    }

    [Fact]
    public void Build_InvalidCounterAtLevelZeroEquivalent_DoesNotCountAsSameLevel()
    {
        // An invalid count reads as 0, which never equals a real level (>= 1), whatever the deferrals say.
        var source = new Dictionary<string, string>
        {
            [DelayedRedeliveryHeaders.Count] = "x",
            [DelayedRedeliveryHeaders.Deferrals] = "9",
        };

        DelayedRedeliveryCopyHeaders.Build(source, level: 1).Deferrals.Should().Be(0);
    }

    [Fact]
    public void Build_CounterBeyondIntRange_Saturates()
    {
        var source = new Dictionary<string, string>
        {
            [DelayedRedeliveryHeaders.Count] = "2",
            [DelayedRedeliveryHeaders.Deferrals] = "99999999999",
        };

        DelayedRedeliveryCopyHeaders.Build(source, level: 2).Deferrals.Should().Be(int.MaxValue);
    }

    [Fact]
    public void Build_KeepsTraceparentAndMessageType()
    {
        const string trace = "00-0af7651916cd43dd8448eb211c80319c-b7ad6b7169203331-01";
        var source = new Dictionary<string, string>
        {
            ["traceparent"] = trace,
            ["BW-MessageType"] = "OrderCreated",
        };

        (Dictionary<string, string> headers, _) = DelayedRedeliveryCopyHeaders.Build(source, level: 1);

        headers.Should().Contain("traceparent", trace);
        headers.Should().Contain("BW-MessageType", "OrderCreated");
    }

    [Fact]
    public void Build_DoesNotMutateSource()
    {
        var source = new Dictionary<string, string>
        {
            ["x-death"] = "d",
            [DelayedRedeliveryHeaders.Count] = "1",
            [DelayedRedeliveryHeaders.Deferrals] = "2",
        };

        _ = DelayedRedeliveryCopyHeaders.Build(source, level: 1);

        source.Should().HaveCount(3);
        source.Should().ContainKey("x-death");
    }

    [Fact]
    public void Build_NullSource_Throws()
    {
        Action act = () => DelayedRedeliveryCopyHeaders.Build(null!, level: 1);

        act.Should().Throw<ArgumentNullException>();
    }

    [Fact]
    public void Build_LevelBelowOne_Throws()
    {
        Action act = () => DelayedRedeliveryCopyHeaders.Build(new Dictionary<string, string>(), level: 0);

        act.Should().Throw<ArgumentOutOfRangeException>();
    }
}
