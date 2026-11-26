using AwesomeAssertions;
using BareWire.Abstractions.Exceptions;
using BareWire.Transport.RabbitMQ.Configuration;

namespace BareWire.UnitTests.Transport.RabbitMq;

public sealed class RabbitMqConfiguratorHostUriRedactionTests
{
    private const string Secret = "s3cr3tP4ss";

    [Theory]
    [InlineData("http://user:" + Secret + "@localhost:5672/")]
    [InlineData("user:" + Secret + "@localhost")]
    [InlineData("amqp:user:" + Secret + "@localhost")]
    public void Build_WhenHostUriInvalid_ExceptionDoesNotEchoCredentials(string uri)
    {
        var configurator = new RabbitMqConfigurator();
        configurator.Host(uri);

        Action act = () => configurator.Build();

        BareWireConfigurationException ex = act.Should().Throw<BareWireConfigurationException>().Which;
        ex.OptionName.Should().Be("Host");
        ex.Message.Should().NotContain(Secret);
        (ex.OptionValue ?? string.Empty).Should().NotContain(Secret);
    }
}
