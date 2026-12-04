using AwesomeAssertions;
using BareWire.Abstractions.Exceptions;
using BareWire.Transport.RabbitMQ;
using BareWire.Transport.RabbitMQ.Configuration;

namespace BareWire.UnitTests.Transport.RabbitMq;

public sealed class RabbitMqConfiguratorDelayedRedeliveryConfirmTimeoutTests
{
    private const string Uri = "amqp://guest:guest@localhost:5672/";

    [Fact]
    public void Build_WhenNotConfigured_DefaultsToFiveSeconds()
    {
        var configurator = new RabbitMqConfigurator();
        configurator.Host(Uri);

        configurator.Build().DelayedRedeliveryConfirmTimeout.Should().Be(TimeSpan.FromSeconds(5));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(10_000)]
    [InlineData(60_000)]
    public void DelayedRedeliveryConfirmTimeout_WithinRange_IsPassedToOptions(int milliseconds)
    {
        var configurator = new RabbitMqConfigurator();
        configurator.Host(Uri);

        configurator.DelayedRedeliveryConfirmTimeout(TimeSpan.FromMilliseconds(milliseconds));

        configurator.Build().DelayedRedeliveryConfirmTimeout.Should().Be(TimeSpan.FromMilliseconds(milliseconds));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(60_001)]
    public void DelayedRedeliveryConfirmTimeout_OutOfRange_ThrowsConfigurationException(int milliseconds)
    {
        var configurator = new RabbitMqConfigurator();

        Action act = () => configurator.DelayedRedeliveryConfirmTimeout(TimeSpan.FromMilliseconds(milliseconds));

        act.Should().Throw<BareWireConfigurationException>()
            .Which.OptionName.Should().Be("DelayedRedeliveryConfirmTimeout");
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(60_001)]
    public void Validate_WhenOptionsConfirmTimeoutOutOfRange_ThrowsConfigurationException(int milliseconds)
    {
        var options = new RabbitMqTransportOptions
        {
            ConnectionString = Uri,
            DelayedRedeliveryConfirmTimeout = TimeSpan.FromMilliseconds(milliseconds),
        };

        Action act = () => options.Validate();

        act.Should().Throw<BareWireConfigurationException>()
            .Which.OptionName.Should().Be("DelayedRedeliveryConfirmTimeout");
    }

    [Fact]
    public void Validate_WhenOptionsConfirmTimeoutDefault_DoesNotThrow()
    {
        var options = new RabbitMqTransportOptions { ConnectionString = Uri };

        Action act = () => options.Validate();

        act.Should().NotThrow();
    }

    [Fact]
    public void DelayedRedeliveryConfirmTimeout_CalledTwice_LastValueWins()
    {
        var configurator = new RabbitMqConfigurator();
        configurator.Host(Uri);

        configurator.DelayedRedeliveryConfirmTimeout(TimeSpan.FromSeconds(10));
        configurator.DelayedRedeliveryConfirmTimeout(TimeSpan.FromSeconds(20));

        configurator.Build().DelayedRedeliveryConfirmTimeout.Should().Be(TimeSpan.FromSeconds(20));
    }
}
