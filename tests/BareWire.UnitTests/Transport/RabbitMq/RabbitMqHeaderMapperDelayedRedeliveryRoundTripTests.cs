using AwesomeAssertions;
using BareWire.Abstractions.Transport;
using BareWire.Transport.RabbitMQ;
using BareWire.Transport.RabbitMQ.Internal;
using RabbitMQ.Client;
using Xunit;

namespace BareWire.UnitTests.Transport.RabbitMq;

/// <summary>
/// Round trip of a delayed redelivery copy: built by the <c>MapOutbound</c> family and read back by
/// <c>MapInbound</c>.
/// </summary>
public sealed class RabbitMqHeaderMapperDelayedRedeliveryRoundTripTests
{
    private static RabbitMqHeaderMapper CreateMapper(bool ignoreUnmapped)
    {
        var config = new RabbitMqHeaderMappingConfigurator();
        if (ignoreUnmapped)
        {
            config.IgnoreUnmappedHeaders();
        }

        return new RabbitMqHeaderMapper(config);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void MapOutboundForDelayedRedelivery_ThenMapInbound_PreservesCounters(bool ignoreUnmapped)
    {
        RabbitMqHeaderMapper mapper = CreateMapper(ignoreUnmapped);

        (BasicProperties props, Dictionary<string, object?> amqp) =
            mapper.MapOutboundForDelayedRedelivery(new Dictionary<string, string>(), level: 3, deferrals: 2);
        props.Headers = amqp;

        Dictionary<string, string> inbound = mapper.MapInbound(props);

        inbound.Should().Contain(DelayedRedeliveryHeaders.Count, "3");
        inbound.Should().Contain(DelayedRedeliveryHeaders.Deferrals, "2");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CopyHeadersBuild_ThroughMapOutboundForDelayedRedelivery_ThenMapInbound_YieldsNextCounters(
        bool ignoreUnmapped)
    {
        RabbitMqHeaderMapper mapper = CreateMapper(ignoreUnmapped);
        var source = new Dictionary<string, string>
        {
            ["x-death"] = "broker",
            [DelayedRedeliveryHeaders.Count] = "2",
            [DelayedRedeliveryHeaders.Deferrals] = "4",
            ["traceparent"] = "00-0af7651916cd43dd8448eb211c80319c-b7ad6b7169203331-01",
        };
        (Dictionary<string, string> copy, int deferrals) = DelayedRedeliveryCopyHeaders.Build(source, level: 2);

        (BasicProperties props, Dictionary<string, object?> amqp) =
            mapper.MapOutboundForDelayedRedelivery(copy, level: 2, deferrals);
        props.Headers = amqp;
        Dictionary<string, string> inbound = mapper.MapInbound(props);

        inbound.Should().Contain(DelayedRedeliveryHeaders.Count, "2");
        inbound.Should().Contain(DelayedRedeliveryHeaders.Deferrals, "5");
        inbound.Should().NotContainKey("x-death");
        inbound.Should().ContainKey("traceparent");
    }

    [Fact]
    public void MapOutboundForDelayedRedelivery_ZeroDeferrals_StampsZero()
    {
        (_, Dictionary<string, object?> amqp) = new RabbitMqHeaderMapper()
            .MapOutboundForDelayedRedelivery(new Dictionary<string, string>(), level: 1, deferrals: 0);

        amqp[DelayedRedeliveryHeaders.Deferrals].Should().Be("0");
        amqp[DelayedRedeliveryHeaders.Count].Should().Be("1");
    }

    [Fact]
    public void MapOutboundForDelayedRedelivery_SetsPersistentDeliveryMode()
    {
        (BasicProperties props, _) = new RabbitMqHeaderMapper()
            .MapOutboundForDelayedRedelivery(new Dictionary<string, string>(), 1, 0);

        props.Persistent.Should().BeTrue();
    }

    [Fact]
    public void MapOutboundForDelayedRedelivery_CallerSuppliedCounters_AreOverwrittenByTransportValues()
    {
        var headers = new Dictionary<string, string>
        {
            [DelayedRedeliveryHeaders.Count] = "99",
            [DelayedRedeliveryHeaders.Deferrals] = "99",
        };

        (_, Dictionary<string, object?> amqp) = new RabbitMqHeaderMapper()
            .MapOutboundForDelayedRedelivery(headers, level: 2, deferrals: 1);

        amqp[DelayedRedeliveryHeaders.Count].Should().Be("2");
        amqp[DelayedRedeliveryHeaders.Deferrals].Should().Be("1");
    }

    [Fact]
    public void MapOutbound_Plain_DoesNotSetPersistentDeliveryMode()
    {
        (BasicProperties props, _) = new RabbitMqHeaderMapper().MapOutbound(new Dictionary<string, string>());

        props.Persistent.Should().BeFalse();
    }
}
