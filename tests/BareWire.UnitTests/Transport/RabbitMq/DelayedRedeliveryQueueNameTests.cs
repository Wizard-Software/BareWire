using AwesomeAssertions;
using BareWire.Transport.RabbitMQ.Internal;

namespace BareWire.UnitTests.Transport.RabbitMq;

public sealed class DelayedRedeliveryQueueNameTests
{
    [Theory]
    [InlineData(0, 0, 10, 0, "10m")]
    [InlineData(0, 0, 30, 0, "30m")]
    [InlineData(0, 1, 0, 0, "1h")]
    [InlineData(0, 4, 0, 0, "4h")]
    [InlineData(0, 1, 30, 0, "90m")]
    [InlineData(0, 0, 1, 30, "90s")]
    [InlineData(0, 0, 0, 45, "45s")]
    [InlineData(1, 0, 0, 0, "1d")]
    [InlineData(1, 12, 0, 0, "36h")]
    [InlineData(1, 2, 3, 4, "93784s")]
    public void FormatInterval_WholeSecondInterval_ReturnsLargestWholeUnitName(
        int days, int hours, int minutes, int seconds, string expected)
    {
        DelayedRedeliveryQueueName.FormatInterval(new TimeSpan(days, hours, minutes, seconds))
            .Should().Be(expected);
    }

    [Fact]
    public void FormatInterval_SameDurationWrittenDifferently_ReturnsSameName()
    {
        DelayedRedeliveryQueueName.FormatInterval(TimeSpan.FromSeconds(90))
            .Should().Be(DelayedRedeliveryQueueName.FormatInterval(TimeSpan.FromMinutes(1.5)));
    }

    [Fact]
    public void Format_EndpointQueueAndInterval_ReturnsLevelQueueName()
    {
        DelayedRedeliveryQueueName.Format("orders", TimeSpan.FromMinutes(10))
            .Should().Be("orders.delayed-redelivery.10m");
    }
}
