using AwesomeAssertions;
using BareWire.Abstractions.Exceptions;
using BareWire.Transport.RabbitMQ;

namespace BareWire.UnitTests.Transport.RabbitMq;

/// <summary>
/// Guards the configuration-time rejection of the header names only the transport may write: the two delayed
/// redelivery counters and <c>BW-Redelivered</c>.
/// </summary>
public sealed class RabbitMqHeaderMappingConfiguratorDelayedRedeliveryTests
{
    [Theory]
    [InlineData("BW-DelayedRedeliveryCount")]
    [InlineData("BW-DelayedRedeliveryDeferrals")]
    [InlineData("bw-delayedredeliverycount")]
    public void MapHeader_CounterAsBareWireHeader_ThrowsConfigurationException(string header)
    {
        var config = new RabbitMqHeaderMappingConfigurator();

        Action act = () => config.MapHeader(header, "x-counter");

        act.Should().Throw<BareWireConfigurationException>().Which.OptionName.Should().Be("HeaderMapping");
        config.CustomMappings.Should().BeEmpty();
    }

    [Theory]
    [InlineData("BW-DelayedRedeliveryCount")]
    [InlineData("BW-DelayedRedeliveryDeferrals")]
    [InlineData("bw-delayedredeliverycount")]
    public void MapHeader_CounterAsTransportHeader_ThrowsConfigurationException(string header)
    {
        var config = new RabbitMqHeaderMappingConfigurator();

        Action act = () => config.MapHeader("x-counter", header);

        act.Should().Throw<BareWireConfigurationException>().Which.OptionName.Should().Be("HeaderMapping");
        config.CustomMappings.Should().BeEmpty();
    }

    [Fact]
    public void MapHeader_OtherReservedHeader_IsAccepted()
    {
        var config = new RabbitMqHeaderMappingConfigurator();

        config.MapHeader("BW-TenantId", "BW-TenantId");

        config.CustomMappings.Should().ContainKey("BW-TenantId").WhoseValue.Should().Be("BW-TenantId");
    }

    [Theory]
    [InlineData("BW-Redelivered", true)]
    [InlineData("bw-redelivered", true)]
    [InlineData("BW-Redelivered", false)]
    [InlineData("bw-redelivered", false)]
    public void MapHeader_RedeliveredHeader_ThrowsConfigurationException(string header, bool asBareWireSide)
    {
        var config = new RabbitMqHeaderMappingConfigurator();

        Action act = asBareWireSide
            ? () => config.MapHeader(header, "x-flag")
            : () => config.MapHeader("x-flag", header);

        act.Should().Throw<BareWireConfigurationException>().Which.OptionName.Should().Be("HeaderMapping");
        config.CustomMappings.Should().BeEmpty();
    }

    [Theory]
    [InlineData("BW-DelayedRedeliveryCount")]
    [InlineData("BW-DelayedRedeliveryDeferrals")]
    [InlineData("BW-Redelivered")]
    [InlineData("bw-redelivered")]
    public void MapCorrelationId_TransportOwnedHeader_ThrowsConfigurationException(string header)
    {
        var config = new RabbitMqHeaderMappingConfigurator();

        Action act = () => config.MapCorrelationId(header);

        act.Should().Throw<BareWireConfigurationException>().Which.OptionName.Should().Be("HeaderMapping");
        config.CorrelationIdMapping.Should().BeNull();
    }

    [Theory]
    [InlineData("BW-DelayedRedeliveryCount")]
    [InlineData("BW-DelayedRedeliveryDeferrals")]
    [InlineData("BW-Redelivered")]
    [InlineData("bw-redelivered")]
    public void MapMessageType_TransportOwnedHeader_ThrowsConfigurationException(string header)
    {
        var config = new RabbitMqHeaderMappingConfigurator();

        Action act = () => config.MapMessageType(header);

        act.Should().Throw<BareWireConfigurationException>().Which.OptionName.Should().Be("HeaderMapping");
        config.MessageTypeMapping.Should().BeNull();
    }

    [Fact]
    public void MapCorrelationId_OrdinaryHeader_IsAccepted()
    {
        var config = new RabbitMqHeaderMappingConfigurator();

        config.MapCorrelationId("x-correlation");

        config.CorrelationIdMapping.Should().Be("x-correlation");
    }

    [Fact]
    public void MapMessageType_OrdinaryHeader_IsAccepted()
    {
        var config = new RabbitMqHeaderMappingConfigurator();

        config.MapMessageType("x-type");

        config.MessageTypeMapping.Should().Be("x-type");
    }
}
