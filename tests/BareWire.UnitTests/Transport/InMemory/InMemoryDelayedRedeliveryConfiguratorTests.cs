using AwesomeAssertions;
using BareWire.Abstractions;
using BareWire.Abstractions.Configuration;
using BareWire.Transport.InMemory;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace BareWire.UnitTests.Transport.InMemory;

public sealed class InMemoryDelayedRedeliveryConfiguratorTests
{
    private static ServiceProvider Build(Action<IInMemoryConfigurator> configure)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddBareWireInMemory(configure);
        return services.BuildServiceProvider();
    }

    private static EndpointBinding SingleBinding(ServiceProvider sp) =>
        sp.GetRequiredService<IReadOnlyList<EndpointBinding>>().Single();

    [Fact]
    public void UseDelayedRedelivery_OnEndpoint_ReachesBindingUnchanged()
    {
        Action<IDelayedRedeliveryConfigurator> d = r => r.Intervals(TimeSpan.FromMinutes(1));

        using ServiceProvider sp = Build(t => t.ReceiveEndpoint("orders", e => e.UseDelayedRedelivery(d)));

        SingleBinding(sp).ConfigureDelayedRedelivery.Should().BeSameAs(d);
    }

    [Fact]
    public void UseDelayedRedelivery_CalledTwiceOnEndpoint_LastCallWins()
    {
        Action<IDelayedRedeliveryConfigurator> first = r => r.Intervals(TimeSpan.FromMinutes(1));
        Action<IDelayedRedeliveryConfigurator> second = r => r.Intervals(TimeSpan.FromMinutes(2));

        using ServiceProvider sp = Build(t => t.ReceiveEndpoint("orders", e =>
        {
            e.UseDelayedRedelivery(first);
            e.UseDelayedRedelivery(second);
        }));

        SingleBinding(sp).ConfigureDelayedRedelivery.Should().BeSameAs(second);
    }

    [Fact]
    public void ReceiveEndpoint_WithoutUseDelayedRedelivery_BindingDelegateIsNull()
    {
        using ServiceProvider sp = Build(t => t.ReceiveEndpoint("orders", e => e.Consumer<TestConsumer, OrderCreated>()));

        SingleBinding(sp).ConfigureDelayedRedelivery.Should().BeNull();
    }

    [Fact]
    public void UseDelayedRedelivery_OnConsumer_ReachesRegistrationUnchanged()
    {
        Action<IDelayedRedeliveryConfigurator> d = r => r.Intervals(TimeSpan.FromMinutes(1));

        using ServiceProvider sp = Build(t => t.ReceiveEndpoint(
            "orders", e => e.Consumer<TestConsumer, OrderCreated>(c => c.UseDelayedRedelivery(d))));

        EndpointBinding binding = SingleBinding(sp);
        binding.Consumers.Single().ConfigureDelayedRedelivery.Should().BeSameAs(d);
        binding.ConfigureDelayedRedelivery.Should().BeNull();
    }

    [Fact]
    public void UseDelayedRedelivery_CalledTwiceOnConsumer_LastCallWins()
    {
        Action<IDelayedRedeliveryConfigurator> first = r => r.Intervals(TimeSpan.FromMinutes(1));
        Action<IDelayedRedeliveryConfigurator> second = r => r.Intervals(TimeSpan.FromMinutes(2));

        using ServiceProvider sp = Build(t => t.ReceiveEndpoint("orders", e => e.Consumer<TestConsumer, OrderCreated>(c =>
        {
            c.UseDelayedRedelivery(first);
            c.UseDelayedRedelivery(second);
        })));

        SingleBinding(sp).Consumers.Single().ConfigureDelayedRedelivery.Should().BeSameAs(second);
    }

    [Fact]
    public void Consumer_WithoutOverride_RegistrationDelegateIsNull()
    {
        using ServiceProvider sp = Build(t => t.ReceiveEndpoint(
            "orders", e => e.Consumer<TestConsumer, OrderCreated>(c => c.RoutingKey("a"))));

        SingleBinding(sp).Consumers.Single().ConfigureDelayedRedelivery.Should().BeNull();
    }

    [Fact]
    public void UseDelayedRedelivery_NullDelegateOnEndpoint_ThrowsArgumentNullException()
    {
        Exception? captured = null;

        Build(t => t.ReceiveEndpoint("orders", e =>
        {
            captured = Record.Exception(() => e.UseDelayedRedelivery(null!));
        })).Dispose();

        captured.Should().BeOfType<ArgumentNullException>();
    }

    [Fact]
    public void UseDelayedRedelivery_NullDelegateOnConsumer_ThrowsArgumentNullException()
    {
        Exception? captured = null;

        Build(t => t.ReceiveEndpoint("orders", e => e.Consumer<TestConsumer, OrderCreated>(c =>
        {
            captured = Record.Exception(() => c.UseDelayedRedelivery(null!));
        }))).Dispose();

        captured.Should().BeOfType<ArgumentNullException>();
    }

    private sealed record OrderCreated(Guid Id);

    private sealed class TestConsumer : IConsumer<OrderCreated>
    {
        public Task ConsumeAsync(ConsumeContext<OrderCreated> context) => Task.CompletedTask;
    }
}
