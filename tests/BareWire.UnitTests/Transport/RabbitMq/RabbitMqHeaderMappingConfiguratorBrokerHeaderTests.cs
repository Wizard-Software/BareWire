using AwesomeAssertions;
using BareWire.Abstractions.Exceptions;
using BareWire.Transport.RabbitMQ;

namespace BareWire.UnitTests.Transport.RabbitMq;

/// <summary>
/// Guards the configuration-time rejection of the AMQP headers the broker itself interprets
/// (<c>x-opt-delivery-time</c>, <c>CC</c>, <c>BCC</c>) or writes (<c>x-death</c> and its summaries,
/// <c>x-delivery-count</c>, <c>x-received-from</c>), mirroring the transport-owned header guard.
/// </summary>
public sealed class RabbitMqHeaderMappingConfiguratorBrokerHeaderTests
{
    [Theory]
    [InlineData("x-opt-delivery-time")]
    [InlineData("X-Opt-Delivery-Time")]
    [InlineData("CC")]
    [InlineData("cc")]
    [InlineData("BCC")]
    [InlineData("bcc")]
    public void MapHeader_BrokerInterpretedHeaderAsTransportHeader_ThrowsConfigurationException(string header)
    {
        var config = new RabbitMqHeaderMappingConfigurator();

        Action act = () => config.MapHeader("ScheduledAt", header);

        BareWireConfigurationException ex = act.Should().Throw<BareWireConfigurationException>().Which;
        ex.OptionName.Should().Be("HeaderMapping");
        ex.Message.Should().Contain(header);
        config.CustomMappings.Should().BeEmpty();
    }

    [Theory]
    [InlineData("x-death")]
    [InlineData("X-Death")]
    [InlineData("x-delivery-count")]
    [InlineData("x-received-from")]
    [InlineData("x-first-death-exchange")]
    [InlineData("x-first-death-queue")]
    [InlineData("x-first-death-reason")]
    [InlineData("x-last-death-exchange")]
    [InlineData("x-last-death-queue")]
    [InlineData("X-Last-Death-Reason")]
    public void MapHeader_BrokerWrittenHeader_ThrowsConfigurationException(string header)
    {
        var asTransport = new RabbitMqHeaderMappingConfigurator();
        var asBareWire = new RabbitMqHeaderMappingConfigurator();
        var asCorrelation = new RabbitMqHeaderMappingConfigurator();
        var asMessageType = new RabbitMqHeaderMappingConfigurator();

        Action toTransport = () => asTransport.MapHeader("Origin", header);
        Action toBareWire = () => asBareWire.MapHeader(header, "x-custom");
        Action toCorrelation = () => asCorrelation.MapCorrelationId(header);
        Action toMessageType = () => asMessageType.MapMessageType(header);

        BareWireConfigurationException ex = toTransport.Should().Throw<BareWireConfigurationException>().Which;
        ex.OptionName.Should().Be("HeaderMapping");
        ex.Message.Should().Contain(header);
        toBareWire.Should().Throw<BareWireConfigurationException>();
        toCorrelation.Should().Throw<BareWireConfigurationException>();
        toMessageType.Should().Throw<BareWireConfigurationException>();
        asTransport.CustomMappings.Should().BeEmpty();
        asBareWire.CustomMappings.Should().BeEmpty();
    }

    [Theory]
    [InlineData("x-death-note")]
    [InlineData("x-first-deaths")]
    [InlineData("x-delivery-counter")]
    public void MapHeader_NameResemblingBrokerWrittenHeader_IsAccepted(string header)
    {
        var config = new RabbitMqHeaderMappingConfigurator();

        config.MapHeader("Origin", header);

        config.CustomMappings.Should().ContainKey("Origin").WhoseValue.Should().Be(header);
    }

    [Fact]
    public void MapHeader_TransportOwnedHeader_MessageListsAllReservedNames()
    {
        var config = new RabbitMqHeaderMappingConfigurator();

        Action act = () => config.MapHeader("Origin", "BW-RedeliveryCount");

        act.Should().Throw<BareWireConfigurationException>().Which.Message
            .Should().Contain("BW-RedeliveryCount").And.Contain("x-death").And.Contain("x-opt-delivery-time");
    }

    [Theory]
    [InlineData("x-opt-delivery-time")]
    [InlineData("CC")]
    [InlineData("BCC")]
    public void MapHeader_BrokerInterpretedHeaderAsBareWireHeader_ThrowsConfigurationException(string header)
    {
        var config = new RabbitMqHeaderMappingConfigurator();

        Action act = () => config.MapHeader(header, "x-custom");

        act.Should().Throw<BareWireConfigurationException>().Which.OptionName.Should().Be("HeaderMapping");
        config.CustomMappings.Should().BeEmpty();
    }

    [Theory]
    [InlineData("x-opt-delivery-time")]
    [InlineData("CC")]
    [InlineData("BCC")]
    public void MapCorrelationId_BrokerInterpretedHeader_ThrowsConfigurationException(string header)
    {
        var config = new RabbitMqHeaderMappingConfigurator();

        Action act = () => config.MapCorrelationId(header);

        act.Should().Throw<BareWireConfigurationException>().Which.OptionName.Should().Be("HeaderMapping");
        config.CorrelationIdMapping.Should().BeNull();
    }

    [Theory]
    [InlineData("x-opt-delivery-time")]
    [InlineData("CC")]
    [InlineData("BCC")]
    public void MapMessageType_BrokerInterpretedHeader_ThrowsConfigurationException(string header)
    {
        var config = new RabbitMqHeaderMappingConfigurator();

        Action act = () => config.MapMessageType(header);

        act.Should().Throw<BareWireConfigurationException>().Which.OptionName.Should().Be("HeaderMapping");
        config.MessageTypeMapping.Should().BeNull();
    }

    [Fact]
    public void MapHeader_OrdinaryCustomHeader_IsAccepted()
    {
        var config = new RabbitMqHeaderMappingConfigurator();

        config.MapHeader("ScheduledAt", "x-scheduled-at");

        config.CustomMappings.Should().ContainKey("ScheduledAt").WhoseValue.Should().Be("x-scheduled-at");
    }
}
