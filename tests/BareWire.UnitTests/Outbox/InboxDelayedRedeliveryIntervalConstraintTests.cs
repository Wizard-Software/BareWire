using AwesomeAssertions;
using BareWire.Outbox;
using Xunit;

namespace BareWire.UnitTests.Outbox;

public sealed class InboxDelayedRedeliveryIntervalConstraintTests
{
    [Theory]
    [InlineData(30.0, 35.0)]   // default: fixed 5 s margin
    [InlineData(49.0, 54.0)]   // below 50 s: 5 s wins
    [InlineData(50.0, 55.0)]   // boundary: 5 s == 10 %
    [InlineData(51.0, 56.1)]   // above 50 s: 10 % wins
    [InlineData(600.0, 660.0)] // 10 min -> 11 min
    [InlineData(1.0, 6.0)]
    public void ComputeMinimumInterval_ForLockTimeout_AddsLargerOfFiveSecondsAndTenPercent(
        double lockSeconds,
        double expectedSeconds) =>
        InboxDelayedRedeliveryIntervalConstraint.ComputeMinimumInterval(TimeSpan.FromSeconds(lockSeconds))
            .Should().Be(TimeSpan.FromSeconds(expectedSeconds));

    [Fact]
    public void ComputeMinimumInterval_NearMaxValue_SaturatesAtMaxValue() =>
        InboxDelayedRedeliveryIntervalConstraint.ComputeMinimumInterval(TimeSpan.MaxValue - TimeSpan.FromSeconds(1))
            .Should().Be(TimeSpan.MaxValue);

    [Fact]
    public void Constructor_DefaultOptions_MinimumIs35SecondsAndMaximumSpanIsSevenDays()
    {
        var constraint = new InboxDelayedRedeliveryIntervalConstraint(OutboxOptions.Default);

        constraint.MinimumInterval.Should().Be(TimeSpan.FromSeconds(35));
        constraint.MaximumSpan.Should().Be(TimeSpan.FromDays(7));
    }

    [Fact]
    public void Constructor_CustomOptions_MaximumSpanEqualsInboxRetention()
    {
        var options = new OutboxOptions
        {
            InboxLockTimeout = TimeSpan.FromSeconds(60),
            InboxRetention = TimeSpan.FromDays(1),
        };

        var constraint = new InboxDelayedRedeliveryIntervalConstraint(options);

        constraint.MinimumInterval.Should().Be(TimeSpan.FromSeconds(66));
        constraint.MaximumSpan.Should().Be(TimeSpan.FromDays(1));
    }

    [Fact]
    public void Source_NamesOutboxInboxAndCurrentValues()
    {
        var constraint = new InboxDelayedRedeliveryIntervalConstraint(OutboxOptions.Default);

        constraint.Source.Should().Contain("Outbox")
            .And.Contain("InboxLockTimeout")
            .And.Contain("InboxRetention")
            .And.Contain("00:00:30");
    }

    [Fact]
    public void Constructor_NullOptions_ThrowsArgumentNullException()
    {
        Action act = () => _ = new InboxDelayedRedeliveryIntervalConstraint(null!);

        act.Should().Throw<ArgumentNullException>();
    }

    [Fact]
    public void Type_IsInternalAndSealed()
    {
        Type type = typeof(InboxDelayedRedeliveryIntervalConstraint);

        type.IsPublic.Should().BeFalse();
        type.IsSealed.Should().BeTrue();
    }

    [Fact]
    public void Constructor_RetentionBarelyAboveLockTimeout_MinimumExceedsMaximumSpan()
    {
        var options = new OutboxOptions
        {
            InboxLockTimeout = TimeSpan.FromSeconds(30),
            InboxRetention = TimeSpan.FromSeconds(31),
        };

        var constraint = new InboxDelayedRedeliveryIntervalConstraint(options);

        constraint.MinimumInterval.Should().Be(TimeSpan.FromSeconds(35));
        constraint.MaximumSpan.Should().Be(TimeSpan.FromSeconds(31));
        constraint.MinimumInterval.Should().BeGreaterThan(constraint.MaximumSpan!.Value);
    }
}
