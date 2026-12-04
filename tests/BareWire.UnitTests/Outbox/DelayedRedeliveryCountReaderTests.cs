using AwesomeAssertions;
using BareWire.DelayedRedelivery;
using BareWire.Outbox.EntityFramework.Internal;
using Xunit;

namespace BareWire.UnitTests.Outbox;

/// <summary>
/// Pins the outbox-local copy of the delayed-redelivery counter grammar against the core parser: the copy must
/// report "positive" for exactly the inputs the core parser reads as a count above zero.
/// </summary>
public sealed class DelayedRedeliveryCountReaderTests
{
    [Theory]
    [InlineData(null, false)]
    [InlineData("", false)]
    [InlineData("0", false)]
    [InlineData("000", false)]
    [InlineData("1", true)]
    [InlineData("007", true)]
    [InlineData("2147483647", true)]
    [InlineData("2147483648", true)]
    [InlineData("9999999999", true)]
    [InlineData("99999999999", true)]
    [InlineData("-1", false)]
    [InlineData("+1", false)]
    [InlineData(" 1", false)]
    [InlineData("1 ", false)]
    [InlineData("1\0", false)]
    [InlineData("\0", false)]
    [InlineData("١", false)]
    [InlineData("１", false)]
    [InlineData("1a", false)]
    public void IsPositive_SameInputs_MatchesCoreDelayedRedeliveryCounter(string? value, bool expected)
    {
        bool actual = DelayedRedeliveryCountReader.IsPositive(value);

        actual.Should().Be(expected);
        actual.Should().Be(DelayedRedeliveryCounter.Read(value, int.MaxValue) > 0);
    }
}
