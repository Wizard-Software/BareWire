using AwesomeAssertions;
using BareWire.Abstractions.Exceptions;
using BareWire.Transport.RabbitMQ;

namespace BareWire.UnitTests.Transport.RabbitMq;

/// <summary>
/// Guards the configuration-time rejection of the AMQP headers the broker itself interprets
/// (<c>x-opt-delivery-time</c>, <c>CC</c>, <c>BCC</c>), mirroring the transport-owned header guard.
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
