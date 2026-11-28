using AwesomeAssertions;
using BareWire.Abstractions;
using BareWire.Abstractions.Configuration;
using BareWire.Abstractions.Exceptions;
using BareWire.Transport.RabbitMQ;
using BareWire.Transport.RabbitMQ.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace BareWire.UnitTests.Transport.RabbitMq;

/// <summary>
/// Tests that the RabbitMQ endpoint and consumer configurators carry the delayed redelivery delegate verbatim
/// into <see cref="EndpointBinding"/> / <see cref="ConsumerRegistration"/>.
/// </summary>
public sealed class RabbitMqDelayedRedeliveryConfiguratorTests
{
    [Fact]
    public void UseDelayedRedelivery_OnEndpoint_DelegateReachesBindingUnchanged()
    {
        Action<IDelayedRedeliveryConfigurator> configure = c => c.Intervals(TimeSpan.FromSeconds(30));

        EndpointBinding binding = ResolveBinding(e =>
        {
            e.UseDelayedRedelivery(configure);
            e.Consumer<FakeConsumer, FakeMessage>();
        });

        binding.ConfigureDelayedRedelivery.Should().BeSameAs(configure);
    }

    [Fact]
    public void Endpoint_WithoutUseDelayedRedelivery_BindingDelegateIsNull()
    {
        EndpointBinding binding = ResolveBinding(e => e.Consumer<FakeConsumer, FakeMessage>());

        binding.ConfigureDelayedRedelivery.Should().BeNull();
    }

    [Fact]
    public void UseDelayedRedelivery_OnEndpointNull_Throws()
    {
        RabbitMqEndpointConfiguration sut = new("orders");

        Action act = () => sut.UseDelayedRedelivery(null!);

        act.Should().Throw<ArgumentNullException>();
    }

    [Fact]
    public void UseDelayedRedelivery_OnConsumer_DelegateReachesRegistration()
    {
        Action<IDelayedRedeliveryConfigurator> configure = c => c.Intervals(TimeSpan.FromSeconds(30));

        EndpointBinding binding = ResolveBinding(e =>
            e.Consumer<FakeConsumer, FakeMessage>(c => c.UseDelayedRedelivery(configure)));

        binding.Consumers.Should().ContainSingle().Which.ConfigureDelayedRedelivery.Should().BeSameAs(configure);
    }

    [Fact]
    public void Consumer_WithoutOverride_RegistrationDelegateIsNull()
    {
        EndpointBinding binding = ResolveBinding(e =>
            e.Consumer<FakeConsumer, FakeMessage>(c => c.RoutingKey("a.*")));

        binding.Consumers.Should().ContainSingle().Which.ConfigureDelayedRedelivery.Should().BeNull();
    }

    [Fact]
    public void DefaultInterfaceMember_WithoutOverride_ThrowsBareWireConfigurationException()
    {
        IConsumerConfigurator<FakeConsumer, FakeMessage> stub = new NoOverrideConsumerConfigurator();

        Action act = () => stub.UseDelayedRedelivery(_ => { });

        act.Should().Throw<BareWireConfigurationException>();
    }

    private static EndpointBinding ResolveBinding(Action<IReceiveEndpointConfigurator> configureEndpoint)
    {
        ServiceCollection services = new();
        services.AddLogging();
        services.AddBareWireRabbitMq(rmq =>
        {
            rmq.Host("amqp://guest:guest@localhost:5672/");
            rmq.ReceiveEndpoint("orders", configureEndpoint);
        });

        using ServiceProvider provider = services.BuildServiceProvider();
        return provider.GetRequiredService<IReadOnlyList<EndpointBinding>>().Should().ContainSingle().Subject;
    }

    private sealed record FakeMessage;

    private sealed class FakeConsumer : IConsumer<FakeMessage>
    {
        public Task ConsumeAsync(ConsumeContext<FakeMessage> context) => Task.CompletedTask;
    }

    private sealed class NoOverrideConsumerConfigurator : IConsumerConfigurator<FakeConsumer, FakeMessage>
    {
        public void RoutingKey(string routingKey) { }

        public void RoutingKeys(params string[] routingKeys) { }

        public void AcceptUntyped() { }

        public void UseMassTransitEnvelope() { }

        public void Retry(Action<IRetryConfigurator> configure) { }
    }
}
