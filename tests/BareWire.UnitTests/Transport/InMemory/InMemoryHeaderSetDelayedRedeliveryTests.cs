using AwesomeAssertions;
using BareWire.Abstractions.Transport;
using BareWire.Transport.InMemory.Internal;
using Xunit;

namespace BareWire.UnitTests.Transport.InMemory;

/// <summary>
/// Tests for <see cref="InMemoryHeaderSet.CreateDelayedRedeliveryCopy"/> and
/// <see cref="DelayedRedeliveryHeaderValues"/>: the cold-path header plumbing of the in-memory delayed
/// redelivery.
/// </summary>
public sealed class InMemoryHeaderSetDelayedRedeliveryTests
{
    private static InMemoryHeaderSet Stamped() =>
        InMemoryHeaderSet.Stamp(
            new Dictionary<string, string> { ["message-id"] = "m-1" },
            exchange: "x",
            routingKey: "rk",
            contentType: "");

    [Fact]
    public void CreateDelayedRedeliveryCopy_OnStampedSet_AddsCountKeepsEntriesAndMessageId()
    {
        InMemoryHeaderSet set = Stamped();

        InMemoryHeaderSet copy = InMemoryHeaderSet.CreateDelayedRedeliveryCopy(set, count: 2, deferrals: 0);

        copy.Should().NotBeSameAs(set);
        copy[DelayedRedeliveryHeaders.Count].Should().Be("2");
        copy.ContainsKey(DelayedRedeliveryHeaders.Deferrals).Should().BeFalse();
        copy.MessageId.Should().Be(set.MessageId);
        copy.Count.Should().Be(set.Count + 1);
        set.ContainsKey(DelayedRedeliveryHeaders.Count).Should().BeFalse(); // source never mutated
    }

    [Fact]
    public void CreateDelayedRedeliveryCopy_WithDeferrals_AddsBothCounters()
    {
        InMemoryHeaderSet set = Stamped();

        InMemoryHeaderSet copy = InMemoryHeaderSet.CreateDelayedRedeliveryCopy(set, count: 1, deferrals: 3);

        copy[DelayedRedeliveryHeaders.Count].Should().Be("1");
        copy[DelayedRedeliveryHeaders.Deferrals].Should().Be("3");
        copy.Count.Should().Be(set.Count + 2);
        copy["BW-Exchange"].Should().Be("x");
        copy["BW-RoutingKey"].Should().Be("rk");
    }

    [Fact]
    public void CreateDelayedRedeliveryCopy_OnSetAlreadyCarryingCounters_ReplacesBothWithoutDuplicates()
    {
        InMemoryHeaderSet first = InMemoryHeaderSet.CreateDelayedRedeliveryCopy(Stamped(), 1, 2);

        InMemoryHeaderSet second = InMemoryHeaderSet.CreateDelayedRedeliveryCopy(first, 2, 0);

        second.Keys.Count(k => k == DelayedRedeliveryHeaders.Count).Should().Be(1);
        second[DelayedRedeliveryHeaders.Count].Should().Be("2");
        second.ContainsKey(DelayedRedeliveryHeaders.Deferrals).Should().BeFalse();
    }

    [Fact]
    public void CreateDelayedRedeliveryCopy_NullSource_Throws() =>
        FluentActions.Invoking(() => InMemoryHeaderSet.CreateDelayedRedeliveryCopy(null!, 1, 0))
            .Should().Throw<ArgumentNullException>();

    [Theory]
    [InlineData(0, 0)]
    [InlineData(-1, 0)]
    [InlineData(1, -1)]
    public void CreateDelayedRedeliveryCopy_InvalidArguments_Throws(int count, int deferrals) =>
        FluentActions.Invoking(() => InMemoryHeaderSet.CreateDelayedRedeliveryCopy(Stamped(), count, deferrals))
            .Should().Throw<ArgumentOutOfRangeException>();

    [Fact]
    public void Stamp_PublisherSuppliesCounterHeaders_StripsThem()
    {
        InMemoryHeaderSet set = InMemoryHeaderSet.Stamp(
            new Dictionary<string, string>
            {
                ["message-id"] = "m-1",
                ["bw-delayedredeliverycount"] = "3",
                [DelayedRedeliveryHeaders.Deferrals] = "1",
            },
            "x",
            "rk",
            "");

        set.Keys.Should().NotContain(k => k.StartsWith("BW-DelayedRedelivery", StringComparison.OrdinalIgnoreCase));
        DelayedRedeliveryHeaderValues.ReadOrZero(set, DelayedRedeliveryHeaders.Count).Should().Be(0);
    }

    [Theory]
    [InlineData(null, 0)]
    [InlineData("7", 7)]
    [InlineData("21", 21)]
    [InlineData("007", 7)]
    [InlineData("-1", 0)]
    [InlineData("x", 0)]
    [InlineData("+3", 0)]
    [InlineData("", 0)]
    [InlineData("5\0", 0)]
    [InlineData(" 5", 0)]
    [InlineData("5 ", 0)]
    [InlineData("٥", 0)] // Arabic-Indic digit five: not an ASCII digit
    [InlineData("2147483647", int.MaxValue)]
    [InlineData("99999999999", int.MaxValue)]
    [InlineData("99999999999999999999999999", int.MaxValue)]
    public void ReadOrZero_Value_ReturnsExpected(string? value, int expected)
    {
        var headers = new Dictionary<string, string>();
        if (value is not null)
        {
            headers["k"] = value;
        }

        DelayedRedeliveryHeaderValues.ReadOrZero(headers, "k").Should().Be(expected);
    }

    [Fact]
    public void ReadOrZero_HeaderNameNull_Throws() =>
        FluentActions.Invoking(() => DelayedRedeliveryHeaderValues.ReadOrZero(new Dictionary<string, string>(), null!))
            .Should().Throw<ArgumentNullException>();

    [Theory]
    [InlineData(0, "0")]
    [InlineData(7, "7")]
    [InlineData(20, "20")]
    [InlineData(21, "21")]
    [InlineData(1000, "1000")]
    public void Format_Value_RoundTripsThroughReadOrZero(int value, string expected)
    {
        // .NET caches small number strings, so an identity check cannot fail; assert observable values instead.
        string text = DelayedRedeliveryHeaderValues.Format(value);

        text.Should().Be(expected);
        DelayedRedeliveryHeaderValues.ReadOrZero(new Dictionary<string, string> { ["k"] = text }, "k").Should().Be(value);
    }

    [Fact]
    public void Format_Negative_Throws() =>
        FluentActions.Invoking(() => DelayedRedeliveryHeaderValues.Format(-1)).Should().Throw<ArgumentOutOfRangeException>();
}
