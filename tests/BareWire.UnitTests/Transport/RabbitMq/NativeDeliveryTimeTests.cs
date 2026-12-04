using AwesomeAssertions;
using BareWire.Transport.RabbitMQ.Internal;
using Xunit;

namespace BareWire.UnitTests.Transport.RabbitMq;

/// <summary>
/// Guards the header name and the due-time arithmetic of the native RabbitMQ delivery-time strategy.
/// </summary>
public sealed class NativeDeliveryTimeTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 29, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void HeaderName_IsXOptDeliveryTime() =>
        NativeDeliveryTime.HeaderName.Should().Be("x-opt-delivery-time");

    [Fact]
    public void ComputeDueUnixMilliseconds_WholeSeconds_AddsMilliseconds() =>
        NativeDeliveryTime.ComputeDueUnixMilliseconds(Now, TimeSpan.FromSeconds(30))
            .Should().Be(Now.ToUnixTimeMilliseconds() + 30_000);

    [Fact]
    public void ComputeDueUnixMilliseconds_SubMillisecondRemainder_RoundsUp() =>
        NativeDeliveryTime.ComputeDueUnixMilliseconds(Now, TimeSpan.FromTicks(TimeSpan.TicksPerMillisecond * 5 + 1))
            .Should().Be(Now.ToUnixTimeMilliseconds() + 6);

    [Fact]
    public void ComputeDueUnixMilliseconds_MaxTtlDelay_DoesNotOverflow() =>
        NativeDeliveryTime.ComputeDueUnixMilliseconds(Now, TimeSpan.FromMilliseconds(uint.MaxValue))
            .Should().Be(Now.ToUnixTimeMilliseconds() + uint.MaxValue);
}
