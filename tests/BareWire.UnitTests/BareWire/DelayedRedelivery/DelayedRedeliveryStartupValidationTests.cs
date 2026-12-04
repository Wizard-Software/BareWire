using AwesomeAssertions;
using BareWire.Abstractions;
using BareWire.Abstractions.Configuration;
using BareWire.Abstractions.Exceptions;
using BareWire.Abstractions.Transport;
using BareWire.DelayedRedelivery;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Xunit;

namespace BareWire.UnitTests.Core.DelayedRedelivery;

public sealed class DelayedRedeliveryStartupValidationTests
{
    private readonly CapturingLogger _logger = new();

    // ── Helpers ────────────────────────────────────────────────────────────────

    private static ConsumerRegistration Registration(
        Type consumer,
        Type message,
        Action<IDelayedRedeliveryConfigurator>? @override = null,
        Action<IRetryConfigurator>? retry = null) =>
        new(consumer, message, ConfigureRetry: retry) { ConfigureDelayedRedelivery = @override };

    private static EndpointBinding Binding(
        Action<IDelayedRedeliveryConfigurator>? endpoint,
        IReadOnlyList<ConsumerRegistration>? consumers = null,
        IReadOnlyList<Type>? rawConsumers = null,
        IReadOnlyList<Type>? sagas = null,
        int retryCount = 0,
        TimeSpan retryInterval = default,
        IConsumerOrderingConfiguration? ordering = null,
        string name = "orders") => new()
    {
        EndpointName = name,
        ConfigureDelayedRedelivery = endpoint,
        Consumers = consumers ?? [],
        RawConsumers = rawConsumers ?? [],
        SagaTypes = sagas ?? [],
        RetryCount = retryCount,
        RetryInterval = retryInterval,
        Ordering = ordering,
    };

    private static EndpointBinding SingleConsumer(
        Action<IDelayedRedeliveryConfigurator>? endpoint,
        int retryCount = 0,
        TimeSpan retryInterval = default) =>
        Binding(
            endpoint,
            [Registration(typeof(OrderConsumer), typeof(OrderCreated))],
            retryCount: retryCount,
            retryInterval: retryInterval);

    private static ITransportAdapter Adapter(
        TransportCapabilities capabilities = TransportCapabilities.DelayedRedelivery,
        TimeSpan? maxDelay = null)
    {
        ITransportAdapter adapter = Substitute.For<ITransportAdapter, IDelayedRedeliveryTransport>();
        adapter.TransportName.Returns("test");
        adapter.Capabilities.Returns(capabilities);
        ((IDelayedRedeliveryTransport)adapter).MaxDelay.Returns(maxDelay ?? TimeSpan.FromDays(1));
        return adapter;
    }

    private DelayedRedeliveryPolicy?[] Validate(
        IReadOnlyList<EndpointBinding> bindings,
        IReadOnlyList<IDelayedRedeliveryIntervalConstraint>? constraints = null,
        ITransportAdapter? adapter = null) =>
        DelayedRedeliveryStartupValidator.Validate(bindings, adapter ?? Adapter(), constraints ?? [], _logger);

    private static Action<IDelayedRedeliveryConfigurator> Levels(params TimeSpan[] intervals) =>
        r => r.Intervals(intervals);

    private static TimeSpan Seconds(int value) => TimeSpan.FromSeconds(value);

    private static TimeSpan Minutes(int value) => TimeSpan.FromMinutes(value);

    private int WarningCount => _logger.Entries.Count(e => e.Level == LogLevel.Warning);

    // ── Consumer override ──────────────────────────────────────────────────────

    [Fact]
    public void Validate_ConsumerOverrideOnMultiConsumerEndpointWithoutEndpointDelegate_Throws()
    {
        EndpointBinding binding = Binding(
            null,
            [
                Registration(typeof(OrderConsumer), typeof(OrderCreated), Levels(Minutes(1))),
                Registration(typeof(OrderConsumer), typeof(OrderShipped)),
            ]);

        Action act = () => Validate([binding]);

        act.Should().Throw<BareWireConfigurationException>()
            .WithMessage("*orders*")
            .Which.Message.Should().Contain(nameof(OrderConsumer));
    }

    [Fact]
    public void Validate_ConsumerOverrideOnEndpointWithRawConsumer_Throws()
    {
        EndpointBinding binding = Binding(
            Levels(Minutes(1)),
            [Registration(typeof(OrderConsumer), typeof(OrderCreated), Levels(Minutes(2)))],
            rawConsumers: [typeof(RawThing)]);

        Action act = () => Validate([binding]);

        act.Should().Throw<BareWireConfigurationException>().WithMessage("*orders*UseDelayedRedelivery*");
    }

    // ── Registered constraints ─────────────────────────────────────────────────

    [Fact]
    public void Validate_NullConstraint_ThrowsNamingIndex()
    {
        // The list is built from a collection expression holding a null element on purpose.
        IDelayedRedeliveryIntervalConstraint[] constraints = [null!];

        Action act = () => Validate([], constraints);

        act.Should().Throw<BareWireConfigurationException>().WithMessage("*DelayedRedeliveryIntervalConstraints[0]*");
    }

    [Fact]
    public void Validate_NegativeConstraintMinimumInterval_ThrowsNamingConstraintType()
    {
        Action act = () => Validate([], [new FakeConstraint(Seconds(-1), null, "bad minimum")]);

        act.Should().Throw<BareWireConfigurationException>()
            .WithMessage($"*{typeof(FakeConstraint).FullName}.MinimumInterval*");
    }

    [Fact]
    public void Validate_ZeroConstraintMaximumSpan_ThrowsNamingConstraintType()
    {
        Action act = () => Validate([], [new FakeConstraint(TimeSpan.Zero, TimeSpan.Zero, "bad span")]);

        act.Should().Throw<BareWireConfigurationException>()
            .WithMessage($"*{typeof(FakeConstraint).FullName}.MaximumSpan*");
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void Validate_EmptyConstraintSource_ThrowsNamingConstraintType(string source)
    {
        Action act = () => Validate([], [new FakeConstraint(TimeSpan.Zero, null, source)]);

        act.Should().Throw<BareWireConfigurationException>()
            .WithMessage($"*{typeof(FakeConstraint).FullName}.Source*");
    }

    [Fact]
    public void Validate_ZeroConstraintMinimumInterval_Succeeds()
    {
        FakeConstraint constraint = new(TimeSpan.Zero, null, "zero");

        Action act = () => Validate([SingleConsumer(Levels(Seconds(30)))], [constraint]);

        act.Should().NotThrow();
    }

    [Fact]
    public void Validate_InvalidConstraintWithoutAnyDelayedRedeliveryEndpoint_Throws()
    {
        Action act = () => Validate([SingleConsumer(null)], [new FakeConstraint(Seconds(-5), null, "bad")]);

        act.Should().Throw<BareWireConfigurationException>().WithMessage("*MinimumInterval*");
    }

    // ── Transport capability ───────────────────────────────────────────────────

    [Fact]
    public void Validate_TransportWithoutCapability_Throws()
    {
        Action act = () => Validate(
            [SingleConsumer(Levels(Minutes(1)))],
            adapter: Adapter(capabilities: TransportCapabilities.None));

        act.Should().Throw<BareWireConfigurationException>().WithMessage("*orders*test*");
    }

    [Fact]
    public void Validate_AdapterNotDelayedRedeliveryTransport_Throws()
    {
        ITransportAdapter adapter = Substitute.For<ITransportAdapter>();
        adapter.TransportName.Returns("plain-transport");
        adapter.Capabilities.Returns(TransportCapabilities.DelayedRedelivery);

        Action act = () => Validate([SingleConsumer(Levels(Minutes(1)))], adapter: adapter);

        act.Should().Throw<BareWireConfigurationException>().WithMessage("*orders*plain-transport*");
    }

    // ── Materialization and level count ────────────────────────────────────────

    [Fact]
    public void Validate_EmptyIntervalsArgumentException_IsWrappedWithEndpointName()
    {
        Action act = () => Validate([SingleConsumer(r => r.Intervals())]);

        act.Should().Throw<BareWireConfigurationException>()
            .WithMessage("*orders*")
            .WithInnerException<ArgumentException>();
    }

    [Fact]
    public void Validate_ZeroLevels_Throws()
    {
        Action act = () => Validate([SingleConsumer(r => r.Handle<TimeoutException>())]);

        act.Should().Throw<BareWireConfigurationException>().WithMessage("*orders*Intervals*0 level(s)*");
    }

    [Fact]
    public void Validate_MoreThanTwentyLevels_Throws()
    {
        Action act = () => Validate([SingleConsumer(Levels(Enumerable.Repeat(Minutes(1), 21).ToArray()))]);

        act.Should().Throw<BareWireConfigurationException>().WithMessage("*orders*21 level(s)*");
    }

    [Fact]
    public void Validate_ExactlyTwentyLevels_Succeeds()
    {
        Action act = () => Validate([SingleConsumer(Levels(Enumerable.Repeat(Minutes(1), 20).ToArray()))]);

        act.Should().NotThrow();
    }

    // ── Interval range ─────────────────────────────────────────────────────────

    [Fact]
    public void Validate_ZeroInterval_Throws()
    {
        EndpointBinding binding = SingleConsumer(r => r.Intervals(TimeSpan.Zero));

        Action act = () => Validate([binding]);

        act.Should().Throw<BareWireConfigurationException>().WithMessage("*orders*Intervals[0]*");
    }

    [Fact]
    public void Validate_NegativeInterval_Throws()
    {
        Action act = () => Validate([SingleConsumer(Levels(Seconds(-1)))]);

        act.Should().Throw<BareWireConfigurationException>().WithMessage("*orders*Intervals[0]*");
    }

    [Fact]
    public void Validate_IntervalAboveTransportMaxDelay_Throws()
    {
        Action act = () => Validate(
            [SingleConsumer(Levels(Minutes(11)))],
            adapter: Adapter(maxDelay: Minutes(10)));

        act.Should().Throw<BareWireConfigurationException>().WithMessage("*orders*Intervals[0]*00:10:00*test*");
    }

    [Fact]
    public void Validate_IntervalEqualToMaxDelay_Succeeds()
    {
        Action act = () => Validate(
            [SingleConsumer(Levels(Minutes(10)))],
            adapter: Adapter(maxDelay: Minutes(10)));

        act.Should().NotThrow();
    }

    [Fact]
    public void Validate_IntervalError_MessageNamesOneBasedLevel()
    {
        Action act = () => Validate([SingleConsumer(Levels(Minutes(1), TimeSpan.Zero))]);

        act.Should().Throw<BareWireConfigurationException>().WithMessage("*Intervals[1]*level 2*");
    }

    // ── Constraint enforcement ─────────────────────────────────────────────────

    [Fact]
    public void Validate_LevelBelowConstraintMinimumInterval_ThrowsNamingSource()
    {
        FakeConstraint constraint = new(Seconds(35), null, "Outbox inbox lock timeout");

        Action act = () => Validate([SingleConsumer(Levels(Seconds(30)))], [constraint]);

        act.Should().Throw<BareWireConfigurationException>()
            .WithMessage("*orders*00:00:35*Outbox inbox lock timeout*");
    }

    [Fact]
    public void Validate_LevelEqualToMinimumInterval_Succeeds()
    {
        FakeConstraint constraint = new(Seconds(30), null, "lock");

        Action act = () => Validate([SingleConsumer(Levels(Seconds(30)))], [constraint]);

        act.Should().NotThrow();
    }

    [Fact]
    public void Validate_LevelBelowAnyOfSeveralConstraints_Throws()
    {
        FakeConstraint first = new(Seconds(10), null, "first source");
        FakeConstraint second = new(Seconds(45), null, "second source");

        Action act = () => Validate([SingleConsumer(Levels(Seconds(30)))], [first, second]);

        act.Should().Throw<BareWireConfigurationException>().WithMessage("*second source*");
    }

    [Fact]
    public void Validate_ScheduleTotalEqualToMaximumSpan_ThrowsNamingSource()
    {
        FakeConstraint constraint = new(TimeSpan.Zero, Minutes(3), "visibility window");

        Action act = () => Validate([SingleConsumer(Levels(Minutes(1), Minutes(2)))], [constraint]);

        act.Should().Throw<BareWireConfigurationException>().WithMessage("*orders*00:03:00*visibility window*");
    }

    [Fact]
    public void Validate_ScheduleTotalBelowMaximumSpan_Succeeds()
    {
        FakeConstraint constraint = new(TimeSpan.Zero, Minutes(4), "visibility window");

        Action act = () => Validate([SingleConsumer(Levels(Minutes(1), Minutes(2)))], [constraint]);

        act.Should().NotThrow();
    }

    [Fact]
    public void Validate_NullMaximumSpan_IgnoresTotal()
    {
        FakeConstraint constraint = new(TimeSpan.Zero, null, "no span");

        Action act = () => Validate(
            [SingleConsumer(Levels(Enumerable.Repeat(Minutes(60), 20).ToArray()))],
            [constraint]);

        act.Should().NotThrow();
    }

    [Fact]
    public void Validate_ScheduleTotalOverflow_SaturatesWithoutException()
    {
        TimeSpan huge = TimeSpan.MaxValue / 10;
        FakeConstraint constraint = new(TimeSpan.Zero, TimeSpan.FromDays(1), "span");

        Action act = () => Validate(
            [SingleConsumer(Levels(Enumerable.Repeat(huge, 20).ToArray()))],
            [constraint],
            Adapter(maxDelay: TimeSpan.MaxValue));

        act.Should().Throw<BareWireConfigurationException>();
    }

    // ── Result ─────────────────────────────────────────────────────────────────

    [Fact]
    public void Validate_NoDelegates_ReturnsNullPolicies()
    {
        DelayedRedeliveryPolicy?[] result = Validate([SingleConsumer(null), SingleConsumer(null)]);

        result.Should().HaveCount(2).And.AllBeEquivalentTo((DelayedRedeliveryPolicy?)null);
        _logger.Entries.Should().BeEmpty();
    }

    [Fact]
    public void Validate_ValidEndpoint_ReturnsPolicyWithConfiguredIntervalsAtBindingIndex()
    {
        DelayedRedeliveryPolicy?[] result = Validate(
            [SingleConsumer(null), SingleConsumer(Levels(Seconds(30), Minutes(5)))]);

        result[0].Should().BeNull();
        result[1].Should().NotBeNull();
        result[1]!.Intervals.Should().Equal(Seconds(30), Minutes(5));
    }

    // ── W1: multiple consumers ─────────────────────────────────────────────────

    [Fact]
    public void Validate_EndpointLevelPolicyOnMultiConsumerEndpoint_LogsWarning()
    {
        EndpointBinding binding = Binding(
            Levels(Minutes(1)),
            [
                Registration(typeof(OrderConsumer), typeof(OrderCreated)),
                Registration(typeof(OrderConsumer), typeof(OrderShipped)),
            ]);

        DelayedRedeliveryPolicy?[] result = Validate([binding]);

        result[0].Should().NotBeNull();
        _logger.Entries.Should().ContainSingle(e => e.Level == LogLevel.Warning)
            .Which.Message.Should().Contain("orders").And.Contain("2");
    }

    [Fact]
    public void Validate_SingleConsumerEndpoint_DoesNotLogMultiConsumerWarning()
    {
        Validate([SingleConsumer(Levels(Minutes(1)))]);

        WarningCount.Should().Be(0);
    }

    [Fact]
    public void Validate_ZeroConsumerEndpoint_DoesNotLogMultiConsumerWarning()
    {
        Validate([Binding(Levels(Minutes(1)))]);

        WarningCount.Should().Be(0);
    }

    // ── W2: retry vs minimum interval ──────────────────────────────────────────

    [Fact]
    public void Validate_EndpointRetryWithoutConstraints_DoesNotWarn()
    {
        Validate([SingleConsumer(Levels(Minutes(1)), retryCount: 100, retryInterval: Seconds(30))]);

        WarningCount.Should().Be(0);
    }

    [Fact]
    public void Validate_EndpointRetryTotalAtLeastMinimumInterval_LogsWarningNamingSource()
    {
        FakeConstraint constraint = new(Seconds(40), null, "lock timeout");

        Validate(
            [SingleConsumer(Levels(Minutes(1)), retryCount: 4, retryInterval: Seconds(10))],
            [constraint]);

        _logger.Entries.Should().ContainSingle(e => e.Level == LogLevel.Warning)
            .Which.Message.Should().Contain("orders").And.Contain("lock timeout");
    }

    [Fact]
    public void Validate_EndpointRetryTotalBelowMinimumInterval_DoesNotWarn()
    {
        FakeConstraint constraint = new(Seconds(40), null, "lock timeout");

        Validate(
            [SingleConsumer(Levels(Minutes(1)), retryCount: 3, retryInterval: Seconds(10))],
            [constraint]);

        WarningCount.Should().Be(0);
    }

    [Fact]
    public void Validate_ConsumerRetryTotalAtLeastMinimumInterval_LogsWarning()
    {
        FakeConstraint constraint = new(Seconds(40), null, "lock timeout");
        EndpointBinding binding = Binding(
            Levels(Minutes(1)),
            [Registration(typeof(OrderConsumer), typeof(OrderCreated), retry: r => r.Interval(5, Seconds(10)))]);

        Validate([binding], [constraint]);

        _logger.Entries.Should().ContainSingle(e => e.Level == LogLevel.Warning)
            .Which.Message.Should().Contain("orders").And.Contain("lock timeout");
    }

    [Fact]
    public void Validate_AllConsumersOverrideRetry_IgnoresEndpointRetry()
    {
        FakeConstraint constraint = new(Seconds(40), null, "lock timeout");
        EndpointBinding binding = Binding(
            Levels(Minutes(1)),
            [Registration(typeof(OrderConsumer), typeof(OrderCreated), retry: r => r.Interval(1, Seconds(1)))],
            retryCount: 100,
            retryInterval: Seconds(30));

        Validate([binding], [constraint]);

        WarningCount.Should().Be(0);
    }

    [Fact]
    public void Validate_ZeroMinimumIntervalWithoutRetry_DoesNotWarn()
    {
        Validate([SingleConsumer(Levels(Minutes(1)))], [new FakeConstraint(TimeSpan.Zero, null, "zero")]);

        WarningCount.Should().Be(0);
    }

    // ── W3: ordered consumption with MaxDeliveryAttempts ───────────────────────

    [Fact]
    public void Validate_OrderedEndpointWithMaxDeliveryAttemptsOne_LogsRedeliveryEffectivelyOffWarning()
    {
        EndpointBinding binding = Binding(
            Levels(Minutes(1)),
            [Registration(typeof(OrderConsumer), typeof(OrderCreated))],
            ordering: new FakeOrdering(maxDeliveryAttempts: 1));

        Validate([binding]);

        _logger.Entries.Should().ContainSingle(e => e.Level == LogLevel.Warning)
            .Which.Message.Should().Contain("orders").And.Contain("MaxDeliveryAttempts 1")
            .And.Contain("effectively off");
    }

    [Fact]
    public void Validate_OrderedEndpointWithMaxDeliveryAttemptsTwo_LogsPoisonNeverParksWarning()
    {
        EndpointBinding binding = Binding(
            Levels(Minutes(1)),
            [Registration(typeof(OrderConsumer), typeof(OrderCreated))],
            ordering: new FakeOrdering(maxDeliveryAttempts: 2));

        Validate([binding]);

        _logger.Entries.Should().ContainSingle(e => e.Level == LogLevel.Warning)
            .Which.Message.Should().Contain("orders").And.Contain("MaxDeliveryAttempts 2")
            .And.Contain("never parks");
    }

    [Fact]
    public void Validate_OrderedEndpointWithoutMaxDeliveryAttempts_DoesNotWarn()
    {
        EndpointBinding binding = Binding(
            Levels(Minutes(1)),
            [Registration(typeof(OrderConsumer), typeof(OrderCreated))],
            ordering: new FakeOrdering(maxDeliveryAttempts: 0));

        Validate([binding]);

        WarningCount.Should().Be(0);
    }

    [Fact]
    public void Validate_OrderedEndpointWithoutDelayedRedelivery_DoesNotWarn()
    {
        EndpointBinding binding = Binding(
            null,
            [Registration(typeof(OrderConsumer), typeof(OrderCreated))],
            ordering: new FakeOrdering(maxDeliveryAttempts: 3));

        Validate([binding]);

        WarningCount.Should().Be(0);
    }

    // ── Warnings are buffered until every check passed ─────────────────────────

    [Fact]
    public void Validate_ErrorOnLaterEndpoint_LogsNoWarnings()
    {
        EndpointBinding warns = Binding(
            Levels(Minutes(1)),
            [
                Registration(typeof(OrderConsumer), typeof(OrderCreated)),
                Registration(typeof(OrderConsumer), typeof(OrderShipped)),
            ],
            name: "first");
        EndpointBinding fails = SingleConsumer(Levels(TimeSpan.Zero));

        Action act = () => Validate([warns, fails]);

        act.Should().Throw<BareWireConfigurationException>();
        WarningCount.Should().Be(0);
    }

    // ── Test types (each test class declares its own copies) ───────────────────

    private sealed record FakeConstraint(TimeSpan MinimumInterval, TimeSpan? MaximumSpan, string Source)
        : IDelayedRedeliveryIntervalConstraint;

    private sealed class FakeOrdering(int maxDeliveryAttempts) : IConsumerOrderingConfiguration
    {
        public string? HeaderName => null;

        public Delegate? Selector => null;

        public Type? SelectorMessageType => null;

        public bool UseCorrelationId => true;

        public int? Concurrency => null;

        public ConsumerOrderingStrategy Strategy => ConsumerOrderingStrategy.Auto;

        public TransportAffinity TransportAffinity => TransportAffinity.None;

        public int MaxDeliveryAttempts { get; } = maxDeliveryAttempts;
    }

    private sealed class CapturingLogger : ILogger
    {
        public List<(LogLevel Level, string Message)> Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
            => Entries.Add((logLevel, formatter(state, exception)));
    }

    private sealed record OrderCreated;

    private sealed record OrderShipped;

    private sealed class OrderConsumer : IConsumer<OrderCreated>, IConsumer<OrderShipped>
    {
        public Task ConsumeAsync(ConsumeContext<OrderCreated> context) => Task.CompletedTask;

        public Task ConsumeAsync(ConsumeContext<OrderShipped> context) => Task.CompletedTask;
    }

    private sealed class RawThing;
}
