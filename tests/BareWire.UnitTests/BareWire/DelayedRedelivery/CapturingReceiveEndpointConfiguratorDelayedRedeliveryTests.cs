using AwesomeAssertions;
using BareWire.Abstractions.Configuration;
using BareWire.Bus;

namespace BareWire.UnitTests.Core.DelayedRedelivery;

public sealed class CapturingReceiveEndpointConfiguratorDelayedRedeliveryTests
{
    [Fact]
    public void UseDelayedRedelivery_FromConsumerDefinitionEndpoint_ThrowsNotSupportedWithMemberName()
    {
        CapturingReceiveEndpointConfigurator sut = new();

        Action act = () => sut.UseDelayedRedelivery(r => r.Intervals(TimeSpan.FromMinutes(1)));

        act.Should().Throw<NotSupportedException>()
            .Which.Message.Should().Contain("UseDelayedRedelivery")
            .And.NotContain(nameof(CapturingReceiveEndpointConfigurator));
    }

    [Fact]
    public void UseDelayedRedelivery_WhenConfigureIsNull_ThrowsArgumentNullException()
    {
        CapturingReceiveEndpointConfigurator sut = new();

        Action act = () => sut.UseDelayedRedelivery(null!);

        act.Should().Throw<ArgumentNullException>();
    }

    [Fact]
    public void UseDelayedRedelivery_WhenRejected_DoesNotMarkConfiguratorDirty()
    {
        CapturingReceiveEndpointConfigurator sut = new();

        Action act = () => ((IReceiveEndpointConfigurator)sut).UseDelayedRedelivery(r => r.Intervals(TimeSpan.FromMinutes(1)));

        act.Should().Throw<NotSupportedException>();
        sut.IsDirty.Should().BeFalse();
    }
}
