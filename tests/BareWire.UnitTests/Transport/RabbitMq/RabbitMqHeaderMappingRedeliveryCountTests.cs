using AwesomeAssertions;
using BareWire.Abstractions.Exceptions;
using BareWire.Transport.RabbitMQ;
using NSubstitute;
using RabbitMQ.Client;
using Xunit;

namespace BareWire.UnitTests.Transport.RabbitMq;

/// <summary>
/// Guards <c>BW-RedeliveryCount</c> (the in-memory redelivery signal the core reads into the redelivered flag) as a
/// header only the transport may write: it can neither be a mapping target or source, nor arrive from the wire.
/// </summary>
public sealed class RabbitMqHeaderMappingRedeliveryCountTests
{
    private const string RedeliveryCount = "BW-RedeliveryCount";

    [Theory]
    [InlineData(RedeliveryCount)]
    [InlineData("bw-redeliverycount")]
    public void MapHeader_RedeliveryCountAsBareWireHeader_Throws(string name)
    {
        var config = new RabbitMqHeaderMappingConfigurator();

        Action act = () => config.MapHeader(name, "x-counter");

        act.Should().Throw<BareWireConfigurationException>().Which.OptionName.Should().Be("HeaderMapping");
        config.CustomMappings.Should().BeEmpty();
    }

    [Theory]
    [InlineData(RedeliveryCount)]
    [InlineData("BW-REDELIVERYCOUNT")]
    public void MapHeader_RedeliveryCountAsTransportHeader_Throws(string name)
    {
        var config = new RabbitMqHeaderMappingConfigurator();

        Action act = () => config.MapHeader("x-counter", name);

        act.Should().Throw<BareWireConfigurationException>().Which.OptionName.Should().Be("HeaderMapping");
        config.CustomMappings.Should().BeEmpty();
    }

    [Fact]
    public void MapCorrelationId_RedeliveryCount_Throws()
    {
        var config = new RabbitMqHeaderMappingConfigurator();

        Action act = () => config.MapCorrelationId(RedeliveryCount);

        act.Should().Throw<BareWireConfigurationException>();
    }

    [Fact]
    public void MapMessageType_RedeliveryCount_Throws()
    {
        var config = new RabbitMqHeaderMappingConfigurator();

        Action act = () => config.MapMessageType(RedeliveryCount);

        act.Should().Throw<BareWireConfigurationException>();
    }

    [Fact]
    public void MapHeader_UnrelatedHeader_DoesNotThrow()
    {
        var config = new RabbitMqHeaderMappingConfigurator();

        Action act = () => config.MapHeader("order-id", "x-order-id");

        act.Should().NotThrow();
        config.CustomMappings.Should().ContainKey("order-id");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void MapInbound_RawRedeliveryCountHeader_IsDropped(bool ignoreUnmappedHeaders)
    {
        var config = new RabbitMqHeaderMappingConfigurator();
        config.IgnoreUnmappedHeaders(ignoreUnmappedHeaders);
        var props = Substitute.For<IReadOnlyBasicProperties>();
        props.MessageId.Returns(string.Empty);
        props.CorrelationId.Returns(string.Empty);
        props.ContentType.Returns(string.Empty);
        props.Type.Returns(string.Empty);
        props.Headers.Returns(new Dictionary<string, object?> { [RedeliveryCount] = "5", ["x-keep"] = "kept" });

        Dictionary<string, string> result = new RabbitMqHeaderMapper(config).MapInbound(props);

        result.Should().NotContainKey(RedeliveryCount);
        result.Should().NotContainKey("bw-redeliverycount");
    }
}
