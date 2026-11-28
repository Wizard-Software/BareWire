using AwesomeAssertions;
using BareWire.Abstractions;
using BareWire.Abstractions.Configuration;
using BareWire.Abstractions.Exceptions;
using BareWire.Abstractions.Outbox;
using BareWire.Abstractions.Transport;
using BareWire.DelayedRedelivery;
using BareWire.Outbox;
using BareWire.Outbox.EntityFramework;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Xunit;

namespace BareWire.UnitTests.Outbox;

public sealed class InboxDelayedRedeliveryIntervalConstraintRegistrationTests
{
    // ── Helpers ────────────────────────────────────────────────────────────────

    private static ServiceCollection OutboxServices(Action<IOutboxConfigurator>? configure = null)
    {
        var services = new ServiceCollection();
        services.AddBareWireOutbox(o => o.UseSqlite("DataSource=:memory:"), configure);
        return services;
    }

    private static IReadOnlyList<IDelayedRedeliveryIntervalConstraint> Constraints(ServiceProvider provider) =>
        [.. provider.GetServices<IDelayedRedeliveryIntervalConstraint>()];

    private static EndpointBinding SingleConsumer(Action<IDelayedRedeliveryConfigurator>? endpoint) => new()
    {
        EndpointName = "orders",
        ConfigureDelayedRedelivery = endpoint,
        Consumers = [new ConsumerRegistration(typeof(OrderConsumer), typeof(OrderCreated))],
        RawConsumers = [],
        SagaTypes = [],
        RetryCount = 0,
        RetryInterval = default,
    };

    private static Action<IDelayedRedeliveryConfigurator> Levels(params TimeSpan[] intervals) =>
        r => r.Intervals(intervals);

    private static ITransportAdapter Adapter()
    {
        ITransportAdapter adapter = Substitute.For<ITransportAdapter, IDelayedRedeliveryTransport>();
        adapter.TransportName.Returns("test");
        adapter.Capabilities.Returns(TransportCapabilities.DelayedRedelivery);
        ((IDelayedRedeliveryTransport)adapter).MaxDelay.Returns(TimeSpan.FromDays(2));
        return adapter;
    }

    // Same method BareWireBusControl.StartAsync calls, fed with the constraints resolved from the container.
    private static void ValidateAtStart(ServiceProvider provider, EndpointBinding binding) =>
        DelayedRedeliveryStartupValidator.Validate(
            [binding],
            Adapter(),
            Constraints(provider),
            NullLogger.Instance);

    // ── Registration ───────────────────────────────────────────────────────────

    [Fact]
    public async Task AddBareWireOutbox_Default_RegistersInboxConstraintWithDefaults()
    {
        ServiceCollection services = OutboxServices();
        await using ServiceProvider provider = services.BuildServiceProvider();

        IDelayedRedeliveryIntervalConstraint constraint =
            provider.GetServices<IDelayedRedeliveryIntervalConstraint>().Should().ContainSingle().Which;

        constraint.Should().BeOfType<InboxDelayedRedeliveryIntervalConstraint>();
        constraint.MinimumInterval.Should().Be(TimeSpan.FromSeconds(35));
        constraint.MaximumSpan.Should().Be(TimeSpan.FromDays(7));
    }

    [Fact]
    public async Task AddBareWireOutbox_CustomLockAndRetention_ConstraintReflectsConfiguredValues()
    {
        ServiceCollection services = OutboxServices(o =>
        {
            o.InboxLockTimeout = TimeSpan.FromSeconds(60);
            o.InboxRetention = TimeSpan.FromDays(1);
        });
        await using ServiceProvider provider = services.BuildServiceProvider();

        IDelayedRedeliveryIntervalConstraint constraint =
            provider.GetServices<IDelayedRedeliveryIntervalConstraint>().Should().ContainSingle().Which;

        constraint.MinimumInterval.Should().Be(TimeSpan.FromSeconds(66));
        constraint.MaximumSpan.Should().Be(TimeSpan.FromDays(1));
    }

    [Fact]
    public async Task AddBareWireOutbox_WithPreRegisteredTransportConstraint_KeepsBothConstraints()
    {
        var services = new ServiceCollection();
        services.AddSingleton<IDelayedRedeliveryIntervalConstraint>(
            new FakeTransportConstraint(TimeSpan.FromSeconds(1), null, "a transport"));
        services.AddBareWireOutbox(o => o.UseSqlite("DataSource=:memory:"));
        await using ServiceProvider provider = services.BuildServiceProvider();

        IReadOnlyList<IDelayedRedeliveryIntervalConstraint> constraints = Constraints(provider);

        constraints.Should().HaveCount(2);
        constraints.Should().ContainSingle(c => c is FakeTransportConstraint);
        constraints.Should().ContainSingle(c => c is InboxDelayedRedeliveryIntervalConstraint);
    }

    // ── Fail-fast at bus start, constraint taken from DI ───────────────────────

    [Fact]
    public async Task Validate_LevelBelowInboxMinimum_ThrowsNamingOutbox()
    {
        await using ServiceProvider provider = OutboxServices().BuildServiceProvider();
        EndpointBinding binding = SingleConsumer(Levels(TimeSpan.FromSeconds(34)));

        Action act = () => ValidateAtStart(provider, binding);

        act.Should().Throw<BareWireConfigurationException>().WithMessage("*Outbox*");
    }

    [Fact]
    public async Task Validate_LevelEqualToInboxMinimum_Passes()
    {
        await using ServiceProvider provider = OutboxServices().BuildServiceProvider();
        EndpointBinding binding = SingleConsumer(Levels(TimeSpan.FromSeconds(35)));

        Action act = () => ValidateAtStart(provider, binding);

        act.Should().NotThrow();
    }

    [Fact]
    public async Task Validate_TotalEqualToInboxRetention_Throws()
    {
        await using ServiceProvider provider = OutboxServices(o =>
        {
            o.InboxRetention = TimeSpan.FromDays(1);
        }).BuildServiceProvider();
        EndpointBinding binding = SingleConsumer(Levels(TimeSpan.FromHours(12), TimeSpan.FromHours(12)));

        Action act = () => ValidateAtStart(provider, binding);

        act.Should().Throw<BareWireConfigurationException>().WithMessage("*Outbox*");
    }

    [Fact]
    public async Task Validate_TotalJustBelowInboxRetention_Passes()
    {
        await using ServiceProvider provider = OutboxServices(o =>
        {
            o.InboxRetention = TimeSpan.FromDays(1);
        }).BuildServiceProvider();
        EndpointBinding binding = SingleConsumer(
            Levels(TimeSpan.FromHours(12), TimeSpan.FromHours(12) - TimeSpan.FromSeconds(1)));

        Action act = () => ValidateAtStart(provider, binding);

        act.Should().NotThrow();
    }

    [Fact]
    public async Task Validate_RetentionBarelyAboveLockTimeout_EndpointWithoutRedelivery_Passes()
    {
        // Minimum 35 s exceeds the 31 s maximum span, so no schedule is possible; the constraint only bites
        // endpoints that use delayed redelivery.
        await using ServiceProvider provider = OutboxServices(o =>
        {
            o.InboxLockTimeout = TimeSpan.FromSeconds(30);
            o.InboxRetention = TimeSpan.FromSeconds(31);
        }).BuildServiceProvider();
        EndpointBinding binding = SingleConsumer(null);

        Action act = () => ValidateAtStart(provider, binding);

        act.Should().NotThrow();
    }

    // ── Test types (each test class declares its own copies) ───────────────────

    private sealed record FakeTransportConstraint(TimeSpan MinimumInterval, TimeSpan? MaximumSpan, string Source)
        : IDelayedRedeliveryIntervalConstraint;

    private sealed record OrderCreated;

    private sealed class OrderConsumer : IConsumer<OrderCreated>
    {
        public Task ConsumeAsync(ConsumeContext<OrderCreated> context) => Task.CompletedTask;
    }
}
