using AwesomeAssertions;
using BareWire.DelayedRedelivery;

namespace BareWire.UnitTests.Core.DelayedRedelivery;

public sealed class DelayedRedeliveryConfiguratorTests
{
    [Fact]
    public void Build_WhenIntervalsWasNeverCalled_ProducesZeroLevels()
    {
        DelayedRedeliveryPolicy policy = new DelayedRedeliveryConfigurator().Build();

        policy.LevelCount.Should().Be(0);
        policy.TryGetNextLevel(0, out _, out _).Should().BeFalse();
    }

    [Fact]
    public void Intervals_WhenNull_ThrowsArgumentNullException()
    {
        DelayedRedeliveryConfigurator sut = new();

        Action act = () => sut.Intervals(null!);

        act.Should().Throw<ArgumentNullException>();
    }

    [Fact]
    public void Intervals_WhenEmpty_ThrowsArgumentException()
    {
        DelayedRedeliveryConfigurator sut = new();

        Action act = () => sut.Intervals();

        act.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void Intervals_WhenCalledTwice_SecondCallReplacesFirst()
    {
        DelayedRedeliveryConfigurator sut = new();
        sut.Intervals(TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(2), TimeSpan.FromMinutes(3));
        sut.Intervals(TimeSpan.FromMinutes(9));

        DelayedRedeliveryPolicy policy = sut.Build();

        policy.Intervals.Should().Equal(TimeSpan.FromMinutes(9));
    }

    [Fact]
    public void Intervals_ReturnsTheSameConfiguratorForChaining()
    {
        DelayedRedeliveryConfigurator sut = new();

        sut.Intervals(TimeSpan.FromMinutes(1)).Should().BeSameAs(sut);
        sut.Handle<TimeoutException>().Should().BeSameAs(sut);
        sut.Ignore<ArgumentException>().Should().BeSameAs(sut);
        sut.FullRetryEachCycle().Should().BeSameAs(sut);
    }

    [Fact]
    public void HandleAndIgnore_WhenCalledTwiceWithSameType_KeepSingleEntry()
    {
        DelayedRedeliveryConfigurator sut = new();
        sut.Handle<TimeoutException>().Handle<TimeoutException>().Ignore<ArgumentException>().Ignore<ArgumentException>();

        DelayedRedeliveryPolicy policy = sut.Build();

        policy.HandledExceptions.Should().Equal(typeof(TimeoutException));
        policy.IgnoredExceptions.Should().Equal(typeof(ArgumentException));
    }

    [Fact]
    public void HandleAndIgnore_WithDifferentTypes_Accumulate()
    {
        DelayedRedeliveryConfigurator sut = new();
        sut.Handle<TimeoutException>().Handle<InvalidOperationException>().Ignore<ArgumentException>();

        DelayedRedeliveryPolicy policy = sut.Build();

        policy.HandledExceptions.Should().Equal(typeof(TimeoutException), typeof(InvalidOperationException));
        policy.IgnoredExceptions.Should().Equal(typeof(ArgumentException));
    }

    [Fact]
    public void FullRetryEachCycle_DefaultsToFalseAndBecomesTrueWhenCalled()
    {
        new DelayedRedeliveryConfigurator().Build().FullRetryEachCycle.Should().BeFalse();

        DelayedRedeliveryConfigurator sut = new();
        sut.FullRetryEachCycle();

        sut.Build().FullRetryEachCycle.Should().BeTrue();
    }
}
