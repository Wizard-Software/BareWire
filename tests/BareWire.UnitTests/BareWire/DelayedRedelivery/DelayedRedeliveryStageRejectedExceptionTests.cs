using AwesomeAssertions;
using BareWire.Abstractions.Exceptions;
using Xunit;

namespace BareWire.UnitTests.Core.DelayedRedelivery;

public sealed class DelayedRedeliveryStageRejectedExceptionTests
{
    [Fact]
    public void Constructor_SetsEndpointNameLevelReasonAndInnerException()
    {
        var inner = new InvalidOperationException("inner");

        var sut = new DelayedRedeliveryRejectedException("orders", 2, "nack", inner);

        sut.EndpointName.Should().Be("orders");
        sut.Level.Should().Be(2);
        sut.Reason.Should().Be("nack");
        sut.InnerException.Should().BeSameAs(inner);
    }

    [Fact]
    public void Constructor_MessageContainsEndpointLevelAndReason()
    {
        var sut = new DelayedRedeliveryRejectedException("orders", 3, "returned: NO_ROUTE");

        sut.Message.Should().Contain("orders").And.Contain("3").And.Contain("returned: NO_ROUTE");
        sut.InnerException.Should().BeNull();
    }

    [Theory]
    [InlineData(null, "r")]
    [InlineData("ep", null)]
    public void Constructor_NullArgument_ThrowsArgumentNullException(string? endpoint, string? reason)
    {
        Action act = () => _ = new DelayedRedeliveryRejectedException(endpoint!, 1, reason!);

        act.Should().Throw<ArgumentNullException>();
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void Constructor_LevelBelowOne_ThrowsArgumentOutOfRangeException(int level)
    {
        Action act = () => _ = new DelayedRedeliveryRejectedException("ep", level, "nack");

        act.Should().Throw<ArgumentOutOfRangeException>();
    }

    [Fact]
    public void Type_IsSealedBareWireException()
    {
        typeof(DelayedRedeliveryRejectedException).IsSealed.Should().BeTrue();
        typeof(DelayedRedeliveryRejectedException).BaseType.Should().Be<BareWireException>();
    }
}
