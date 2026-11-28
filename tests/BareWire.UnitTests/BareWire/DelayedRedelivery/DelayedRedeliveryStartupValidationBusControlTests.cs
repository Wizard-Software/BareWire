using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using AwesomeAssertions;
using BareWire.Abstractions;
using BareWire.Abstractions.Configuration;
using BareWire.Abstractions.Exceptions;
using BareWire.Abstractions.Pipeline;
using BareWire.Abstractions.Serialization;
using BareWire.Abstractions.Topology;
using BareWire.Abstractions.Transport;
using BareWire.Bus;
using BareWire.Configuration;
using BareWire.FlowControl;
using BareWire.Pipeline;
using BareWire.Serialization;
using BareWire.Serialization.Json;
using BareWire.Transport.InMemory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Xunit;

namespace BareWire.UnitTests.Core.DelayedRedelivery;

/// <summary>
/// Integration of the delayed redelivery startup validation into <see cref="BareWireBusControl.StartAsync"/>:
/// where it runs relative to the other start checks, that a rejected start has no side effects, and how the
/// registered interval constraints reach it.
/// </summary>
public sealed class DelayedRedeliveryStartupValidationBusControlTests
{
    // Thread-safe: consume loops started by a successful StartAsync may log concurrently.
    private sealed class CapturingLogger<T> : ILogger<T>
    {
        public ConcurrentQueue<(LogLevel Level, string Message)> Entries { get; } = new();

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
            => Entries.Enqueue((logLevel, formatter(state, exception)));
    }

    private sealed record Harness(
        BareWireBusControl Control,
        ITransportAdapter Adapter,
        CapturingLogger<BareWireBusControl> Logger);

    private sealed record FakeConstraint(TimeSpan MinimumInterval, TimeSpan? MaximumSpan, string Source)
        : IDelayedRedeliveryIntervalConstraint;

    private sealed record OrderCreated;

    private sealed record OrderShipped;

    private sealed class OrderConsumer : IConsumer<OrderCreated>, IConsumer<OrderShipped>
    {
        public Task ConsumeAsync(ConsumeContext<OrderCreated> context) => Task.CompletedTask;

        public Task ConsumeAsync(ConsumeContext<OrderShipped> context) => Task.CompletedTask;
    }

    private static async IAsyncEnumerable<InboundMessage> EmptyConsumeAsync(
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await Task.CompletedTask.ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        yield break;
    }

    private static Harness CreateHarness(
        IReadOnlyList<EndpointBinding> bindings,
        IReadOnlyList<IDelayedRedeliveryIntervalConstraint>? constraints = null,
        bool passConstraints = true)
    {
        ITransportAdapter adapter = Substitute.For<ITransportAdapter, IDelayedRedeliveryTransport>();
        adapter.TransportName.Returns("bus-control-test");
        adapter.Capabilities.Returns(TransportCapabilities.DelayedRedelivery);
        ((IDelayedRedeliveryTransport)adapter).MaxDelay.Returns(TimeSpan.FromDays(1));
        adapter.DeployTopologyAsync(Arg.Any<TopologyDeclaration>(), Arg.Any<CancellationToken>())
               .Returns(Task.CompletedTask);
        adapter.ConsumeAsync(Arg.Any<string>(), Arg.Any<FlowControlOptions>(), Arg.Any<CancellationToken>())
               .Returns(callInfo => EmptyConsumeAsync(callInfo.ArgAt<CancellationToken>(2)));
        adapter.ClearReceivedCalls();

        IMessageSerializer serializer = Substitute.For<IMessageSerializer>();
        serializer.ContentType.Returns("application/json");

        IDeserializerResolver resolver = Substitute.For<IDeserializerResolver>();

        IServiceScopeFactory scopeFactory = Substitute.For<IServiceScopeFactory>();
        IServiceScope scope = Substitute.For<IServiceScope>();
        IServiceProvider provider = Substitute.For<IServiceProvider>();
        scopeFactory.CreateScope().Returns(scope);
        scope.ServiceProvider.Returns(provider);
        provider.GetService(typeof(IEnumerable<IMessageMiddleware>)).Returns(Array.Empty<IMessageMiddleware>());

        MiddlewareChain chain = new([]);
        FlowController flowController = new(NullLogger<FlowController>.Instance);
        MessagePipeline pipeline = new(
            chain, resolver, NullLogger<MessagePipeline>.Instance, new NullInstrumentation());

        BareWireBus bus = new(
            adapter,
            new DefaultSerializerResolver(serializer),
            pipeline,
            flowController,
            new PublishFlowControlOptions(),
            NullLogger<BareWireBus>.Instance,
            new NullInstrumentation());

        BusConfigurator configurator = new();
        configurator.HasInMemoryTransport = true;

        CapturingLogger<BareWireBusControl> logger = new();
        BusShutdownOptions shutdown = new() { DrainTimeout = TimeSpan.FromMilliseconds(50) };

        // The constructor default (no constraints) exists for tests only; the DI factory always passes the
        // registered constraints (covered by AddBareWire_RegisteredConstraint_IsPassedToBusControl).
        BareWireBusControl control = passConstraints
            ? new(
                bus, adapter, flowController, configurator, logger, topology: null, bindings, resolver,
                scopeFactory, new NullInstrumentation(), NullLoggerFactory.Instance, sagaDispatchers: [],
                shutdownOptions: shutdown, delayedRedeliveryConstraints: constraints)
            : new(
                bus, adapter, flowController, configurator, logger, topology: null, bindings, resolver,
                scopeFactory, new NullInstrumentation(), NullLoggerFactory.Instance, sagaDispatchers: [],
                shutdownOptions: shutdown);

        return new Harness(control, adapter, logger);
    }

    private static EndpointBinding Binding(
        Action<IDelayedRedeliveryConfigurator>? delayedRedelivery,
        int retryCount = 0,
        IReadOnlyList<ConsumerRegistration>? consumers = null)
        => new()
        {
            EndpointName = "orders",
            RetryCount = retryCount,
            ConfigureDelayedRedelivery = delayedRedelivery,
            Consumers = consumers ?? [new ConsumerRegistration(typeof(OrderConsumer), typeof(OrderCreated))],
        };

    private static async Task CleanupAsync(Harness h)
    {
        await h.Control.StopAsync(CancellationToken.None);
        await h.Control.DisposeAsync();
    }

    [Fact]
    public async Task StartAsync_InvalidDelayedRedelivery_ThrowsBeforeAnySideEffect()
    {
        Harness h = CreateHarness([Binding(r => r.Intervals(TimeSpan.Zero))]);

        Func<Task> act = () => h.Control.StartAsync(TestContext.Current.CancellationToken);

        await act.Should().ThrowAsync<BareWireConfigurationException>();
        await h.Adapter.DidNotReceive()
            .DeployTopologyAsync(Arg.Any<TopologyDeclaration>(), Arg.Any<CancellationToken>());
        h.Adapter.DidNotReceive()
            .ConsumeAsync(Arg.Any<string>(), Arg.Any<FlowControlOptions>(), Arg.Any<CancellationToken>());
        h.Logger.Entries.Should().NotContain(e => e.Message.Contains("starting", StringComparison.OrdinalIgnoreCase));

        // The bus was never marked started, so stopping it is a no-op and does not throw.
        Func<Task> stop = () => h.Control.StopAsync(TestContext.Current.CancellationToken);
        await stop.Should().NotThrowAsync();
        await h.Control.DisposeAsync();
    }

    [Fact]
    public async Task StartAsync_InvalidRetryAndInvalidDelayedRedelivery_ReportsRetryFirst()
    {
        Harness h = CreateHarness([Binding(r => r.Intervals(TimeSpan.Zero), retryCount: -1)]);

        Func<Task> act = () => h.Control.StartAsync(TestContext.Current.CancellationToken);

        await act.Should().ThrowAsync<BareWireConfigurationException>().WithMessage("*RetryCount*");
        await h.Control.DisposeAsync();
    }

    [Fact]
    public async Task StartAsync_ConstraintFromConstructor_IsEnforced()
    {
        Harness h = CreateHarness(
            [Binding(r => r.Intervals(TimeSpan.FromSeconds(30)))],
            [new FakeConstraint(TimeSpan.FromSeconds(35), null, "constructor constraint")]);

        Func<Task> act = () => h.Control.StartAsync(TestContext.Current.CancellationToken);

        await act.Should().ThrowAsync<BareWireConfigurationException>().WithMessage("*constructor constraint*");
        await h.Control.DisposeAsync();
    }

    [Fact]
    public async Task StartAsync_WithoutConstraintsParameter_ValidatesWithoutConstraints()
    {
        Harness h = CreateHarness([Binding(r => r.Intervals(TimeSpan.FromSeconds(30)))], passConstraints: false);

        Func<Task> act = () => h.Control.StartAsync(TestContext.Current.CancellationToken);

        await act.Should().NotThrowAsync();
        await CleanupAsync(h);
    }

    [Fact]
    public async Task StartAsync_ValidDelayedRedelivery_LogsWarningsBeforeStarting()
    {
        EndpointBinding binding = Binding(
            r => r.Intervals(TimeSpan.FromMinutes(1)),
            consumers:
            [
                new ConsumerRegistration(typeof(OrderConsumer), typeof(OrderCreated)),
                new ConsumerRegistration(typeof(OrderConsumer), typeof(OrderShipped)),
            ]);
        Harness h = CreateHarness([binding]);

        await h.Control.StartAsync(TestContext.Current.CancellationToken);

        List<(LogLevel Level, string Message)> entries = [.. h.Logger.Entries];
        int warningIndex = entries.FindIndex(e => e.Level == LogLevel.Warning && e.Message.Contains("orders"));
        int startingIndex = entries.FindIndex(e => e.Message.Contains("starting", StringComparison.OrdinalIgnoreCase));
        warningIndex.Should().BeGreaterThanOrEqualTo(0);
        startingIndex.Should().BeGreaterThanOrEqualTo(0);
        warningIndex.Should().BeLessThan(startingIndex);
        await CleanupAsync(h);
    }

    [Fact]
    public async Task AddBareWire_RegisteredConstraint_IsPassedToBusControl()
    {
        ServiceCollection services = new();
        services.AddLogging();
        services.AddBareWireJsonSerializer();
        services.AddBareWireInMemory(t =>
        {
            t.AutoDeclareEndpointQueues();
            t.ReceiveEndpoint("orders", e =>
            {
                e.Consumer<DiConsumer, DiMessage>();
                e.UseDelayedRedelivery(r => r.Intervals(TimeSpan.FromSeconds(30)));
            });
        });
        services.AddBareWire(_ => { });
        services.AddSingleton<IDelayedRedeliveryIntervalConstraint>(
            new FakeConstraint(TimeSpan.FromSeconds(35), null, "test constraint"));

        await using ServiceProvider sp = services.BuildServiceProvider();
        IBusControl bus = sp.GetRequiredService<IBusControl>();

        Func<Task> act = () => bus.StartAsync(TestContext.Current.CancellationToken);

        await act.Should().ThrowAsync<BareWireConfigurationException>().WithMessage("*test constraint*");
    }

    private sealed record DiMessage(Guid Id);

    private sealed class DiConsumer : IConsumer<DiMessage>
    {
        public Task ConsumeAsync(ConsumeContext<DiMessage> context) => Task.CompletedTask;
    }
}
