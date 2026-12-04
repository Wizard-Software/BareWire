using AwesomeAssertions;
using BareWire.Abstractions.Configuration;
using BareWire.DelayedRedelivery;

namespace BareWire.UnitTests.Core.DelayedRedelivery;

public sealed class DelayedRedeliveryPolicyMaterializerTests
{
    [Fact]
    public void Materialize_WhenDelegateIsNull_ReturnsNull()
    {
        DelayedRedeliveryPolicyMaterializer.Materialize(null).Should().BeNull();
    }

    [Fact]
    public void Materialize_WithDelegate_BuildsPolicyFromConfigurator()
    {
        DelayedRedeliveryPolicy? policy = DelayedRedeliveryPolicyMaterializer.Materialize(
            r => r.Intervals(TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(5))
                .Ignore<ArgumentException>()
                .FullRetryEachCycle());

        policy.Should().NotBeNull();
        policy!.Intervals.Should().Equal(TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(5));
        policy.IgnoredExceptions.Should().Equal(typeof(ArgumentException));
        policy.FullRetryEachCycle.Should().BeTrue();
    }

    [Fact]
    public void Materialize_WhenCalledTwice_RunsDelegateTwiceAndReturnsDistinctPolicies()
    {
        int calls = 0;
        Action<IDelayedRedeliveryConfigurator> configure = r =>
        {
            calls++;
            r.Intervals(TimeSpan.FromMinutes(1));
        };

        DelayedRedeliveryPolicy? first = DelayedRedeliveryPolicyMaterializer.Materialize(configure);
        DelayedRedeliveryPolicy? second = DelayedRedeliveryPolicyMaterializer.Materialize(configure);

        calls.Should().Be(2);
        first.Should().NotBeNull();
        second.Should().NotBeNull();
        first.Should().NotBeSameAs(second);
    }

    [Fact]
    public void Materialize_WhenDelegateConfiguresNothing_ProducesZeroLevelPolicy()
    {
        DelayedRedeliveryPolicyMaterializer.Materialize(_ => { })!.LevelCount.Should().Be(0);
    }

    [Fact]
    public void Materialize_WhenDelegateThrows_PropagatesException()
    {
        Action act = () => DelayedRedeliveryPolicyMaterializer.Materialize(r => r.Intervals());

        act.Should().Throw<ArgumentException>();
    }
}
