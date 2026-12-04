using AwesomeAssertions;
using BareWire.Abstractions;
using BareWire.Abstractions.Configuration;
using BareWire.Configuration;
using BareWire.DelayedRedelivery;

namespace BareWire.UnitTests.Core.DelayedRedelivery;

public sealed class DelayedRedeliveryCarrierTests
{
    private static readonly TimeSpan OneMinute = TimeSpan.FromMinutes(1);

    // ── Core configurators ─────────────────────────────────────────────────────

    [Fact]
    public void ConfigureDelayedRedelivery_OnEndpointWithoutCall_IsNull()
    {
        ReceiveEndpointConfiguration sut = new("orders");

        sut.ConfigureDelayedRedelivery.Should().BeNull();
    }

    [Fact]
    public void UseDelayedRedelivery_OnEndpoint_StoresDelegateForMaterialization()
    {
        ReceiveEndpointConfiguration sut = new("orders");

        sut.UseDelayedRedelivery(r => r.Intervals(TimeSpan.FromMinutes(10)));

        DelayedRedeliveryPolicyMaterializer.Materialize(sut.ConfigureDelayedRedelivery)!.LevelCount.Should().Be(1);
    }

    [Fact]
    public void UseDelayedRedelivery_OnEndpointCalledTwice_SecondCallReplacesFirst()
    {
        ReceiveEndpointConfiguration sut = new("orders");
        sut.UseDelayedRedelivery(r => r.Intervals(OneMinute));
        sut.UseDelayedRedelivery(r => r.Intervals(OneMinute, OneMinute, OneMinute));

        DelayedRedeliveryPolicyMaterializer.Materialize(sut.ConfigureDelayedRedelivery)!.LevelCount.Should().Be(3);
    }

    [Fact]
    public void UseDelayedRedelivery_OnEndpointWithNull_ThrowsArgumentNullException()
    {
        ReceiveEndpointConfiguration sut = new("orders");

        Action act = () => sut.UseDelayedRedelivery(null!);

        act.Should().Throw<ArgumentNullException>();
    }

    [Fact]
    public void UseDelayedRedelivery_OnConsumerWithNull_ThrowsArgumentNullException()
    {
        ConsumerConfigurator<DualConsumer, FirstMessage> sut = new();

        Action act = () => sut.UseDelayedRedelivery(null!);

        act.Should().Throw<ArgumentNullException>();
    }

    [Fact]
    public void Consumer_WithoutOverride_RegistrationCarrierIsNull()
    {
        ReceiveEndpointConfiguration sut = new("orders");

        sut.Consumer<DualConsumer, FirstMessage>(c => c.RoutingKey("a"));

        sut.ConsumerRegistrations[0].ConfigureDelayedRedelivery.Should().BeNull();
    }

    [Fact]
    public void UseDelayedRedelivery_OnConsumerCalledTwice_SecondCallReplacesFirst()
    {
        ReceiveEndpointConfiguration sut = new("orders");
        sut.Consumer<DualConsumer, FirstMessage>(c =>
        {
            c.UseDelayedRedelivery(r => r.Intervals(OneMinute));
            c.UseDelayedRedelivery(r => r.Intervals(OneMinute, OneMinute));
        });

        DelayedRedeliveryPolicyMaterializer
            .Materialize(sut.ConsumerRegistrations[0].ConfigureDelayedRedelivery)!.LevelCount.Should().Be(2);
    }

    [Fact]
    public void UseDelayedRedelivery_SameConsumerTypeRegisteredTwice_KeepsOverridePerRegistration()
    {
        ReceiveEndpointConfiguration sut = new("orders");
        sut.Consumer<DualConsumer, FirstMessage>(c => c.UseDelayedRedelivery(r => r.Intervals(OneMinute)));
        sut.Consumer<DualConsumer, SecondMessage>(c => c.UseDelayedRedelivery(
            r => r.Intervals(TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(10))));

        DelayedRedeliveryPolicyMaterializer
            .Materialize(sut.ConsumerRegistrations[0].ConfigureDelayedRedelivery)!.LevelCount.Should().Be(1);
        DelayedRedeliveryPolicyMaterializer
            .Materialize(sut.ConsumerRegistrations[1].ConfigureDelayedRedelivery)!.LevelCount.Should().Be(2);
    }

    [Fact]
    public void Configurators_DoNotRunTheDelegate_OnlyMaterializeDoes()
    {
        int calls = 0;
        Action<IDelayedRedeliveryConfigurator> configure = r =>
        {
            calls++;
            r.Intervals(OneMinute);
        };
        ReceiveEndpointConfiguration sut = new("orders");

        sut.UseDelayedRedelivery(configure);
        sut.Consumer<DualConsumer, FirstMessage>(c => c.UseDelayedRedelivery(configure));

        calls.Should().Be(0);

        DelayedRedeliveryPolicyMaterializer.Materialize(sut.ConfigureDelayedRedelivery);

        calls.Should().Be(1);
    }

    // ── Public carriers ────────────────────────────────────────────────────────

    [Fact]
    public void ConsumerRegistration_WithoutCarrier_HasNullConfigureDelayedRedelivery()
    {
        ConsumerRegistration sut = new(typeof(DualConsumer), typeof(FirstMessage));

        sut.ConfigureDelayedRedelivery.Should().BeNull();
    }

    [Fact]
    public void ConsumerRegistration_WithCarrier_ParticipatesInEqualityAndWith()
    {
        Action<IDelayedRedeliveryConfigurator> carrier = r => r.Intervals(OneMinute);
        Action<IDelayedRedeliveryConfigurator> other = r => r.Intervals(OneMinute);
        ConsumerRegistration baseline = new(typeof(DualConsumer), typeof(FirstMessage));

        ConsumerRegistration withCarrier = baseline with { ConfigureDelayedRedelivery = carrier };

        withCarrier.ConfigureDelayedRedelivery.Should().BeSameAs(carrier);
        withCarrier.Should().NotBe(baseline);
        withCarrier.Should().Be(baseline with { ConfigureDelayedRedelivery = carrier });
        withCarrier.Should().NotBe(baseline with { ConfigureDelayedRedelivery = other });
        (withCarrier with { ConfigureRetry = null }).ConfigureDelayedRedelivery.Should().BeSameAs(carrier);
    }

    [Fact]
    public void ConsumerRegistration_DeconstructAndConstructorShape_AreUnchanged()
    {
        ConsumerRegistration sut = new(typeof(DualConsumer), typeof(FirstMessage), ["a"], true, true, null, 4, 2);

        sut.Deconstruct(
            out Type consumerType,
            out Type messageType,
            out IReadOnlyList<string>? routingKeys,
            out bool acceptUntyped,
            out bool useMassTransitEnvelope,
            out Action<IRetryConfigurator>? configureRetry,
            out int? prefetchCount,
            out int? concurrentMessageLimit);

        consumerType.Should().Be<DualConsumer>();
        messageType.Should().Be<FirstMessage>();
        routingKeys.Should().Equal("a");
        acceptUntyped.Should().BeTrue();
        useMassTransitEnvelope.Should().BeTrue();
        configureRetry.Should().BeNull();
        prefetchCount.Should().Be(4);
        concurrentMessageLimit.Should().Be(2);
        typeof(ConsumerRegistration).GetConstructors().Single(c => c.GetParameters().Length > 0)
            .GetParameters().Should().HaveCount(8);
    }

    [Fact]
    public void EndpointBinding_WithoutInitialization_HasNullConfigureDelayedRedelivery()
    {
        EndpointBinding sut = new() { EndpointName = "orders" };

        sut.ConfigureDelayedRedelivery.Should().BeNull();
    }

    [Fact]
    public void WithConsumers_WhenBindingCarriesDelegate_PreservesIt()
    {
        Action<IDelayedRedeliveryConfigurator> carrier = r => r.Intervals(OneMinute);
        EndpointBinding sut = new() { EndpointName = "orders", ConfigureDelayedRedelivery = carrier };

        EndpointBinding copy = sut.WithConsumers([new ConsumerRegistration(typeof(DualConsumer), typeof(FirstMessage))]);

        copy.ConfigureDelayedRedelivery.Should().BeSameAs(carrier);
    }

    [Fact]
    public void WithConsumersAndEndpointSettings_WhenBindingCarriesDelegate_PreservesIt()
    {
        Action<IDelayedRedeliveryConfigurator> carrier = r => r.Intervals(OneMinute);
        EndpointBinding sut = new() { EndpointName = "orders", ConfigureDelayedRedelivery = carrier };

        EndpointBinding copy = sut.WithConsumersAndEndpointSettings(
            [new ConsumerRegistration(typeof(DualConsumer), typeof(FirstMessage))],
            prefetchCount: 4,
            concurrentMessageLimit: 2,
            retryCount: 1,
            retryInterval: TimeSpan.FromSeconds(1),
            serializerOverrideType: null,
            deserializerOverrideType: null);

        copy.ConfigureDelayedRedelivery.Should().BeSameAs(carrier);
    }

    [Fact]
    public void Merge_WhenRegistrationCarriesDelegate_PreservesIt()
    {
        Action<IDelayedRedeliveryConfigurator> carrier = r => r.Intervals(OneMinute);
        ConsumerRegistration existing = new(typeof(DualConsumer), typeof(FirstMessage))
        {
            ConfigureDelayedRedelivery = carrier,
        };
        ConsumerDefinitionConfigurator<DualConsumer> definition = new();
        definition.RoutingKey("orders.#");
        definition.Retry(c => c.Interval(2, TimeSpan.FromMilliseconds(1)));

        ConsumerRegistration merged = definition.Merge(existing);

        merged.ConfigureDelayedRedelivery.Should().BeSameAs(carrier);
    }

    private sealed record FirstMessage;

    private sealed record SecondMessage;

    private sealed class DualConsumer : IConsumer<FirstMessage>, IConsumer<SecondMessage>
    {
        public Task ConsumeAsync(ConsumeContext<FirstMessage> context) => Task.CompletedTask;

        public Task ConsumeAsync(ConsumeContext<SecondMessage> context) => Task.CompletedTask;
    }
}
