using AwesomeAssertions;
using BareWire.DelayedRedelivery;
using BareWire.Transport.InMemory.Internal;
using BareWire.Transport.RabbitMQ;
using Xunit;

namespace BareWire.UnitTests.Core.DelayedRedelivery;

public sealed class RedeliveredDetectionTests
{
    [Fact]
    public void RedeliveredHeaderName_CoreAndRabbitMqMapper_AreIdentical() =>
        RedeliveredDetection.RedeliveredHeaderName.Should().Be(RabbitMqHeaderMapper.RedeliveredHeaderName);

    [Fact]
    public void InMemoryRedeliveryCountHeaderName_CoreAndInMemory_AreIdentical() =>
        RedeliveredDetection.InMemoryRedeliveryCountHeaderName.Should().Be(InMemoryHeaderNames.RedeliveryCount);

    [Theory]
    [InlineData("BW-Redelivered", "true", true)]
    [InlineData("BW-RedeliveryCount", "1", true)]
    [InlineData("BW-RedeliveryCount", "0", false)]
    [InlineData("BW-RedeliveryCount", "abc", false)]
    [InlineData("other", "1", false)]
    public void IsRedelivered_WithHeader_ReturnsExpected(string key, string value, bool expected) =>
        RedeliveredDetection.IsRedelivered(new Dictionary<string, string> { [key] = value }).Should().Be(expected);

    [Fact]
    public void IsRedelivered_WithHugeCount_ReturnsTrue() =>
        RedeliveredDetection.IsRedelivered(
            new Dictionary<string, string> { ["BW-RedeliveryCount"] = "99999999999999999999" }).Should().BeTrue();

    [Fact]
    public void IsRedelivered_NoHeaders_ReturnsFalse() =>
        RedeliveredDetection.IsRedelivered(new Dictionary<string, string>()).Should().BeFalse();
}
