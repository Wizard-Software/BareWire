using AwesomeAssertions;
using BareWire.Abstractions;
using BareWire.Abstractions.Configuration;
using BareWire.DelayedRedelivery;

namespace BareWire.UnitTests.Core.DelayedRedelivery;

public sealed class DelayedRedeliveryEffectivePolicyTests
{
    private static readonly Action<IDelayedRedeliveryConfigurator> EndpointLevel =
        r => r.Intervals(TimeSpan.FromMinutes(1));

    private static readonly Action<IDelayedRedeliveryConfigurator> ConsumerLevel =
        r => r.Intervals(TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(10));

    private static ConsumerRegistration Registration(
        Type consumer, Type message, Action<IDelayedRedeliveryConfigurator>? @override = null) =>
        new(consumer, message) { ConfigureDelayedRedelivery = @override };

    private static EndpointBinding Binding(
        Action<IDelayedRedeliveryConfigurator>? endpoint,
        IReadOnlyList<ConsumerRegistration>? consumers = null,
        IReadOnlyList<Type>? rawConsumers = null,
        IReadOnlyList<Type>? sagas = null) => new()
    {
        EndpointName = "orders",
        ConfigureDelayedRedelivery = endpoint,
        Consumers = consumers ?? [],
        RawConsumers = rawConsumers ?? [],
        SagaTypes = sagas ?? [],
    };

    // ── IsSingleConsumerEndpoint ───────────────────────────────────────────────

    [Fact]
    public void IsSingleConsumerEndpoint_WithExactlyOneTypedConsumer_ReturnsTrue()
    {
        EndpointBinding binding = Binding(null, [Registration(typeof(OrderConsumer), typeof(OrderCreated))]);

        DelayedRedeliveryEffectivePolicy.IsSingleConsumerEndpoint(binding).Should().BeTrue();
    }

    [Fact]
    public void IsSingleConsumerEndpoint_WithNoConsumers_ReturnsFalse()
    {
        DelayedRedeliveryEffectivePolicy.IsSingleConsumerEndpoint(Binding(null)).Should().BeFalse();
    }

    [Fact]
    public void IsSingleConsumerEndpoint_WithTwoTypedConsumers_ReturnsFalse()
    {
        EndpointBinding binding = Binding(
            null,
            [
                Registration(typeof(OrderConsumer), typeof(OrderCreated)),
                Registration(typeof(OrderConsumer), typeof(OrderShipped)),
            ]);

        DelayedRedeliveryEffectivePolicy.IsSingleConsumerEndpoint(binding).Should().BeFalse();
    }

    [Fact]
    public void IsSingleConsumerEndpoint_WithTypedConsumerAndRawConsumer_ReturnsFalse()
    {
        EndpointBinding binding = Binding(
            null,
            [Registration(typeof(OrderConsumer), typeof(OrderCreated))],
            rawConsumers: [typeof(RawThing)]);

        DelayedRedeliveryEffectivePolicy.IsSingleConsumerEndpoint(binding).Should().BeFalse();
    }

    [Fact]
    public void IsSingleConsumerEndpoint_WithTypedConsumerAndSaga_ReturnsFalse()
    {
        EndpointBinding binding = Binding(
            null,
            [Registration(typeof(OrderConsumer), typeof(OrderCreated))],
            sagas: [typeof(SagaThing)]);

        DelayedRedeliveryEffectivePolicy.IsSingleConsumerEndpoint(binding).Should().BeFalse();
    }

    [Fact]
    public void IsSingleConsumerEndpoint_WhenBindingIsNull_ThrowsArgumentNullException()
    {
        Action act = () => DelayedRedeliveryEffectivePolicy.IsSingleConsumerEndpoint(null!);

        act.Should().Throw<ArgumentNullException>();
    }

    // ── Resolve / HasUnsupportedConsumerOverride ───────────────────────────────

    [Fact]
    public void Resolve_WhenSingleConsumerCarriesOverride_ReturnsConsumerDelegate()
    {
        EndpointBinding binding = Binding(
            EndpointLevel,
            [Registration(typeof(OrderConsumer), typeof(OrderCreated), ConsumerLevel)]);

        DelayedRedeliveryEffectivePolicy.Resolve(binding).Should().BeSameAs(ConsumerLevel);
        DelayedRedeliveryEffectivePolicy.HasUnsupportedConsumerOverride(binding).Should().BeFalse();
    }

    [Fact]
    public void Resolve_WhenSingleConsumerCarriesOverrideAndEndpointHasNone_ReturnsConsumerDelegate()
    {
        EndpointBinding binding = Binding(
            null,
            [Registration(typeof(OrderConsumer), typeof(OrderCreated), ConsumerLevel)]);

        DelayedRedeliveryEffectivePolicy.Resolve(binding).Should().BeSameAs(ConsumerLevel);
    }

    [Fact]
    public void Resolve_WhenSingleConsumerHasNoOverride_ReturnsEndpointDelegate()
    {
        EndpointBinding binding = Binding(
            EndpointLevel,
            [Registration(typeof(OrderConsumer), typeof(OrderCreated))]);

        DelayedRedeliveryEffectivePolicy.Resolve(binding).Should().BeSameAs(EndpointLevel);
        DelayedRedeliveryEffectivePolicy.HasUnsupportedConsumerOverride(binding).Should().BeFalse();
    }

    [Fact]
    public void Resolve_WhenNeitherEndpointNorConsumerConfigured_ReturnsNullAndMaterializesNull()
    {
        EndpointBinding binding = Binding(null, [Registration(typeof(OrderConsumer), typeof(OrderCreated))]);

        DelayedRedeliveryEffectivePolicy.Resolve(binding).Should().BeNull();
        DelayedRedeliveryEffectivePolicy.Materialize(binding).Should().BeNull();
        DelayedRedeliveryEffectivePolicy.HasUnsupportedConsumerOverride(binding).Should().BeFalse();
    }

    [Fact]
    public void Resolve_WhenTwoConsumersAndOneCarriesOverride_ReturnsEndpointDelegateAndFlagsOverride()
    {
        EndpointBinding binding = Binding(
            EndpointLevel,
            [
                Registration(typeof(OrderConsumer), typeof(OrderCreated), ConsumerLevel),
                Registration(typeof(OrderConsumer), typeof(OrderShipped)),
            ]);

        DelayedRedeliveryEffectivePolicy.Resolve(binding).Should().BeSameAs(EndpointLevel);
        DelayedRedeliveryEffectivePolicy.HasUnsupportedConsumerOverride(binding).Should().BeTrue();
    }

    [Fact]
    public void Resolve_WhenMultipleRegistrationsOneWithOverrideAndNoEndpointDelegate_ReturnsNullAndFlagsOverride()
    {
        EndpointBinding binding = Binding(
            null,
            [
                Registration(typeof(OrderConsumer), typeof(OrderCreated), ConsumerLevel),
                Registration(typeof(OrderConsumer), typeof(OrderShipped)),
            ]);

        DelayedRedeliveryEffectivePolicy.Resolve(binding).Should().BeNull();
        DelayedRedeliveryEffectivePolicy.HasUnsupportedConsumerOverride(binding).Should().BeTrue();
    }

    [Fact]
    public void Resolve_WhenTypedOverrideAlongsideRawConsumer_ReturnsEndpointDelegateAndFlagsOverride()
    {
        EndpointBinding binding = Binding(
            EndpointLevel,
            [Registration(typeof(OrderConsumer), typeof(OrderCreated), ConsumerLevel)],
            rawConsumers: [typeof(RawThing)]);

        DelayedRedeliveryEffectivePolicy.Resolve(binding).Should().BeSameAs(EndpointLevel);
        DelayedRedeliveryEffectivePolicy.HasUnsupportedConsumerOverride(binding).Should().BeTrue();
    }

    [Fact]
    public void Resolve_WhenTypedOverrideAlongsideSaga_ReturnsEndpointDelegateAndFlagsOverride()
    {
        EndpointBinding binding = Binding(
            EndpointLevel,
            [Registration(typeof(OrderConsumer), typeof(OrderCreated), ConsumerLevel)],
            sagas: [typeof(SagaThing)]);

        DelayedRedeliveryEffectivePolicy.Resolve(binding).Should().BeSameAs(EndpointLevel);
        DelayedRedeliveryEffectivePolicy.HasUnsupportedConsumerOverride(binding).Should().BeTrue();
    }

    [Fact]
    public void HasUnsupportedConsumerOverride_WhenManyConsumersWithoutOverride_ReturnsFalse()
    {
        EndpointBinding binding = Binding(
            EndpointLevel,
            [
                Registration(typeof(OrderConsumer), typeof(OrderCreated)),
                Registration(typeof(OrderConsumer), typeof(OrderShipped)),
            ]);

        DelayedRedeliveryEffectivePolicy.HasUnsupportedConsumerOverride(binding).Should().BeFalse();
    }

    [Fact]
    public void Resolve_WhenEndpointHasNoTypedConsumers_ReturnsEndpointDelegate()
    {
        EndpointBinding binding = Binding(EndpointLevel, rawConsumers: [typeof(RawThing)]);

        DelayedRedeliveryEffectivePolicy.Resolve(binding).Should().BeSameAs(EndpointLevel);
        DelayedRedeliveryEffectivePolicy.HasUnsupportedConsumerOverride(binding).Should().BeFalse();
    }

    [Fact]
    public void Materialize_BuildsPolicyFromTheDelegateChosenByResolve()
    {
        EndpointBinding binding = Binding(
            EndpointLevel,
            [Registration(typeof(OrderConsumer), typeof(OrderCreated), ConsumerLevel)]);

        DelayedRedeliveryPolicy? policy = DelayedRedeliveryEffectivePolicy.Materialize(binding);

        policy.Should().NotBeNull();
        policy!.LevelCount.Should().Be(2); // the override's two levels, not the endpoint's one
    }

    [Fact]
    public void Materialize_WhenCalledTwice_ReturnsDistinctPolicies()
    {
        EndpointBinding binding = Binding(EndpointLevel);

        DelayedRedeliveryEffectivePolicy.Materialize(binding)
            .Should().NotBeSameAs(DelayedRedeliveryEffectivePolicy.Materialize(binding));
    }

    [Fact]
    public void AllMethods_WhenBindingIsNull_ThrowArgumentNullException()
    {
        Action resolve = () => DelayedRedeliveryEffectivePolicy.Resolve(null!);
        Action unsupported = () => DelayedRedeliveryEffectivePolicy.HasUnsupportedConsumerOverride(null!);
        Action materialize = () => DelayedRedeliveryEffectivePolicy.Materialize(null!);

        resolve.Should().Throw<ArgumentNullException>();
        unsupported.Should().Throw<ArgumentNullException>();
        materialize.Should().Throw<ArgumentNullException>();
    }

    private sealed record OrderCreated;

    private sealed record OrderShipped;

    private sealed class OrderConsumer : IConsumer<OrderCreated>, IConsumer<OrderShipped>
    {
        public Task ConsumeAsync(ConsumeContext<OrderCreated> context) => Task.CompletedTask;

        public Task ConsumeAsync(ConsumeContext<OrderShipped> context) => Task.CompletedTask;
    }

    private sealed class RawThing;

    private sealed class SagaThing;
}
