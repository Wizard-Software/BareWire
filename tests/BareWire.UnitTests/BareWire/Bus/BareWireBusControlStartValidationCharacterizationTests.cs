using System.Collections.Concurrent;
using System.Reflection;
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
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Xunit;

namespace BareWire.UnitTests.Core.Bus;

/// <summary>
/// Characterization tests for the validation phase of <see cref="BareWireBusControl.StartAsync"/>.
/// They freeze the order in which configuration is validated, the guarantee that a validation
/// failure before the bus is marked started has no side effects, and the current behaviour of the
/// validations that run inside the endpoint loop after the bus is already marked started.
/// </summary>
public sealed class BareWireBusControlStartValidationCharacterizationTests
{
    // Thread-safe: consume loops started by a successful StartAsync may log concurrently.
    private sealed class CapturingLogger<T> : ILogger<T>
    {
        public ConcurrentQueue<(LogLevel Level, EventId EventId, string Message)> Entries { get; } = new();

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
            => Entries.Enqueue((logLevel, eventId, formatter(state, exception)));
    }

    private sealed record Harness(
        BareWireBusControl Control,
        BareWireBus Bus,
        ITransportAdapter Adapter,
        CapturingLogger<BareWireBusControl> Logger);

    private static async IAsyncEnumerable<InboundMessage> EmptyConsumeAsync(
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await Task.CompletedTask.ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        yield break;
    }

    // adapterRegistered == false passes a null adapter to BareWireBusControl (missing transport), while
    // BareWireBus still receives the substitute so that assertions can prove nothing was invoked on it.
    private static Harness CreateHarness(
        IReadOnlyList<EndpointBinding> bindings,
        TopologyDeclaration? topology = null,
        bool adapterRegistered = true,
        IDeserializerResolver? deserializerResolver = null,
        Action<BusConfigurator>? configure = null,
        TransportCapabilities capabilities = TransportCapabilities.None)
    {
        ITransportAdapter adapter = Substitute.For<ITransportAdapter>();
        adapter.TransportName.Returns("characterization");
        adapter.Capabilities.Returns(capabilities);
        adapter.DeployTopologyAsync(Arg.Any<TopologyDeclaration>(), Arg.Any<CancellationToken>())
               .Returns(Task.CompletedTask);
        adapter.ConsumeAsync(Arg.Any<string>(), Arg.Any<FlowControlOptions>(), Arg.Any<CancellationToken>())
               .Returns(callInfo => EmptyConsumeAsync(callInfo.ArgAt<CancellationToken>(2)));
        adapter.ClearReceivedCalls();

        IMessageSerializer serializer = Substitute.For<IMessageSerializer>();
        serializer.ContentType.Returns("application/json");

        IDeserializerResolver resolver = deserializerResolver ?? Substitute.For<IDeserializerResolver>();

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
        configure?.Invoke(configurator);

        CapturingLogger<BareWireBusControl> logger = new();

        BareWireBusControl control = new(
            bus,
            adapterRegistered ? adapter : null,
            flowController,
            configurator,
            logger,
            topology,
            bindings,
            resolver,
            scopeFactory,
            new NullInstrumentation(),
            NullLoggerFactory.Instance,
            sagaDispatchers: [],
            shutdownOptions: new BusShutdownOptions { DrainTimeout = TimeSpan.FromMilliseconds(50) });

        return new Harness(control, bus, adapter, logger);
    }

    private static EndpointBinding Binding(
        string name,
        int retryCount = 0,
        TimeSpan retryInterval = default,
        IReadOnlyList<ConsumerRegistration>? consumers = null,
        IConsumerOrderingConfiguration? ordering = null)
        => new()
        {
            EndpointName = name,
            RetryCount = retryCount,
            RetryInterval = retryInterval,
            Consumers = consumers ?? [],
            Ordering = ordering,
        };

    private static ConsumerRegistration Consumer(
        bool acceptUntyped = false,
        bool useMassTransitEnvelope = false,
        Action<IRetryConfigurator>? configureRetry = null)
        => new(
            typeof(RegionEuConsumer),
            typeof(TransferInitiated),
            AcceptUntyped: acceptUntyped,
            UseMassTransitEnvelope: useMassTransitEnvelope,
            ConfigureRetry: configureRetry);

    private static Task PublisherTaskOf(BareWireBus bus)
    {
        FieldInfo? field = typeof(BareWireBus)
            .GetField("_publisherTask", BindingFlags.Instance | BindingFlags.NonPublic);
        field.Should().NotBeNull("the publish-loop task field must exist for the no-side-effects assertions");
        return (Task)field!.GetValue(bus)!;
    }

    // Names of the adapter methods that were actually invoked; property getters are ignored so the
    // "no side effects" assertions do not depend on property reads.
    private static List<string> AdapterMethodCalls(ITransportAdapter adapter)
        => adapter.ReceivedCalls()
            .Select(static call => call.GetMethodInfo().Name)
            .Where(static name => !name.StartsWith("get_", StringComparison.Ordinal))
            .ToList();

    private static async Task CleanupAsync(Harness h)
    {
        await h.Control.StopAsync(CancellationToken.None);
        await h.Control.DisposeAsync();
    }

    // ── Validation order ──────────────────────────────────────────────────────

    [Fact]
    public async Task StartAsync_TransportMissingAndRetryInvalid_ThrowsTransportErrorFirst()
    {
        Harness h = CreateHarness([Binding("first-queue", retryCount: 101)], adapterRegistered: false);

        try
        {
            Func<Task> act = () => h.Control.StartAsync(TestContext.Current.CancellationToken);

            (await act.Should().ThrowAsync<BareWireConfigurationException>())
                .Which.OptionName.Should().Be("Transport");
        }
        finally
        {
            await CleanupAsync(h);
        }
    }

    [Fact]
    public async Task StartAsync_EndpointRetryAndConsumerRetryBothInvalid_ThrowsEndpointRetryCountErrorFirst()
    {
        Harness h = CreateHarness(
            [Binding("retry-queue", retryCount: 101, consumers: [Consumer(configureRetry: static _ => { })])]);

        try
        {
            Func<Task> act = () => h.Control.StartAsync(TestContext.Current.CancellationToken);

            (await act.Should().ThrowAsync<BareWireConfigurationException>())
                .Which.OptionName.Should().Be("retry-queue.RetryCount");
        }
        finally
        {
            await CleanupAsync(h);
        }
    }

    [Fact]
    public async Task StartAsync_TwoBindingsWithInvalidRetry_ThrowsForFirstDeclaredBinding()
    {
        Harness h = CreateHarness([Binding("first-queue", retryCount: 101), Binding("second-queue", retryCount: -1)]);

        try
        {
            Func<Task> act = () => h.Control.StartAsync(TestContext.Current.CancellationToken);

            (await act.Should().ThrowAsync<BareWireConfigurationException>())
                .Which.OptionName.Should().Be("first-queue.RetryCount");
        }
        finally
        {
            await CleanupAsync(h);
        }
    }

    [Fact]
    public async Task StartAsync_RetryInvalidOnUntypedEndpoint_ThrowsBeforeUntypedDiagnostic()
    {
        Harness h = CreateHarness(
            [Binding("untyped-queue", retryCount: 101, consumers: [Consumer(acceptUntyped: true)])]);

        try
        {
            Func<Task> act = () => h.Control.StartAsync(TestContext.Current.CancellationToken);

            (await act.Should().ThrowAsync<BareWireConfigurationException>())
                .Which.OptionName.Should().Be("untyped-queue.RetryCount");
            h.Logger.Entries.Should().NotContain(static entry => entry.Level == LogLevel.Warning);
        }
        finally
        {
            await CleanupAsync(h);
        }
    }

    [Fact]
    public async Task StartAsync_RetryValidOnUntypedEndpoint_EmitsUntypedDiagnosticWarning()
    {
        Harness h = CreateHarness(
            [Binding("untyped-queue", retryCount: 0, consumers: [Consumer(acceptUntyped: true)])]);

        try
        {
            await h.Control.StartAsync(TestContext.Current.CancellationToken);

            h.Logger.Entries.Should().Contain(
                static entry => entry.Level == LogLevel.Warning && entry.Message.Contains("untyped-queue"));
        }
        finally
        {
            await CleanupAsync(h);
        }
    }

    [Fact]
    public async Task StartAsync_ReceiveEndpointConfigInvalidAndRetryInvalid_ThrowsReceiveEndpointErrorFirst()
    {
        Harness h = CreateHarness(
            [Binding("retry-queue", retryCount: 101)],
            configure: static c => c.AddReceiveEndpoint("empty-endpoint", static _ => { }));

        try
        {
            Func<Task> act = () => h.Control.StartAsync(TestContext.Current.CancellationToken);

            (await act.Should().ThrowAsync<BareWireConfigurationException>())
                .Which.OptionName.Should().Be("ReceiveEndpoint[empty-endpoint].Consumers");
        }
        finally
        {
            await CleanupAsync(h);
        }
    }

    [Fact]
    public async Task StartAsync_TransportMissingAndReceiveEndpointInvalid_ThrowsTransportErrorFirst()
    {
        Harness h = CreateHarness(
            [],
            adapterRegistered: false,
            configure: static c => c.AddReceiveEndpoint("empty-endpoint", static _ => { }));

        try
        {
            Func<Task> act = () => h.Control.StartAsync(TestContext.Current.CancellationToken);

            (await act.Should().ThrowAsync<BareWireConfigurationException>())
                .Which.OptionName.Should().Be("Transport");
        }
        finally
        {
            await CleanupAsync(h);
        }
    }

    [Fact]
    public async Task StartAsync_EndpointRetryIntervalAndConsumerRetryBothInvalid_ThrowsEndpointRetryIntervalErrorFirst()
    {
        Harness h = CreateHarness(
        [
            Binding(
                "interval-queue",
                retryCount: 1,
                retryInterval: TimeSpan.FromHours(2),
                consumers: [Consumer(configureRetry: static _ => { })]),
        ]);

        try
        {
            Func<Task> act = () => h.Control.StartAsync(TestContext.Current.CancellationToken);

            (await act.Should().ThrowAsync<BareWireConfigurationException>())
                .Which.OptionName.Should().Be("interval-queue.RetryInterval");
        }
        finally
        {
            await CleanupAsync(h);
        }
    }

    // ── No side effects when pre-start validation throws ──────────────────────

    [Fact]
    public async Task StartAsync_WhenRetryValidationThrows_HasNoSideEffects()
    {
        Harness h = CreateHarness(
            [Binding("side-effect-queue", retryCount: 101, consumers: [Consumer()])],
            topology: new TopologyDeclaration());

        try
        {
            Func<Task> act = () => h.Control.StartAsync(TestContext.Current.CancellationToken);

            await act.Should().ThrowAsync<BareWireConfigurationException>();
            AdapterMethodCalls(h.Adapter).Should().BeEmpty();
            PublisherTaskOf(h.Bus).Should().BeSameAs(Task.CompletedTask);
            h.Logger.Entries.Should().BeEmpty();
        }
        finally
        {
            await CleanupAsync(h);
        }
    }

    [Fact]
    public async Task StartAsync_WhenTransportValidationThrows_HasNoSideEffects()
    {
        Harness h = CreateHarness([], topology: new TopologyDeclaration(), adapterRegistered: false);

        try
        {
            Func<Task> act = () => h.Control.StartAsync(TestContext.Current.CancellationToken);

            await act.Should().ThrowAsync<BareWireConfigurationException>();
            PublisherTaskOf(h.Bus).Should().BeSameAs(Task.CompletedTask);
            h.Logger.Entries.Should().BeEmpty();
            AdapterMethodCalls(h.Adapter).Should().BeEmpty();
        }
        finally
        {
            await CleanupAsync(h);
        }
    }

    [Fact]
    public async Task StopAsync_AfterFailedStart_DoesNotTouchTransport()
    {
        Harness h = CreateHarness(
            [Binding("side-effect-queue", retryCount: 101, consumers: [Consumer()])],
            topology: new TopologyDeclaration());

        try
        {
            Func<Task> start = () => h.Control.StartAsync(TestContext.Current.CancellationToken);
            await start.Should().ThrowAsync<BareWireConfigurationException>();

            Func<Task> stop = () => h.Control.StopAsync(TestContext.Current.CancellationToken);
            await stop.Should().NotThrowAsync();

            AdapterMethodCalls(h.Adapter).Should().BeEmpty();
            await start.Should().ThrowAsync<BareWireConfigurationException>();
        }
        finally
        {
            await CleanupAsync(h);
        }
    }

    // ── Validation inside the endpoint loop (after the bus is marked started) ─

    /// <summary>
    /// Pinned known gap: this validation runs inside the endpoint loop, after the bus is marked started
    /// and topology is deployed, so a failure leaves the bus half-started: topology stays deployed, the
    /// publish loop runs, and consume loops of endpoints started before the failing one keep running until
    /// StopAsync. Invert these assertions once the validation moves before the started flag is set.
    /// </summary>
    [Fact]
    public async Task StartAsync_MassTransitEnvelopeDeserializerMissing_ThrowsAfterBusMarkedStarted()
    {
        IMessageDeserializer jsonDeserializer = Substitute.For<IMessageDeserializer>();
        jsonDeserializer.ContentType.Returns("application/json");
        IDeserializerResolver resolver = Substitute.For<IDeserializerResolver>();
        resolver.Resolve("application/vnd.masstransit+json").Returns(jsonDeserializer);

        Harness h = CreateHarness(
            [Binding("envelope-queue", consumers: [Consumer(useMassTransitEnvelope: true)])],
            topology: new TopologyDeclaration(),
            deserializerResolver: resolver);

        try
        {
            Func<Task> first = () => h.Control.StartAsync(TestContext.Current.CancellationToken);
            await first.Should().ThrowAsync<BareWireConfigurationException>();

            // The started flag was already set before the endpoint loop validated the configuration.
            Func<Task> second = () => h.Control.StartAsync(TestContext.Current.CancellationToken);
            await second.Should().ThrowAsync<InvalidOperationException>();

            // Consume tasks are settled by StopAsync before asserting that the failing endpoint never consumed.
            await h.Control.StopAsync(TestContext.Current.CancellationToken);
            AdapterMethodCalls(h.Adapter).Should().Equal("DeployTopologyAsync");
        }
        finally
        {
            await CleanupAsync(h);
        }
    }

    /// <summary>
    /// Pinned known gap: this validation runs inside the endpoint loop, after the bus is marked started
    /// and topology is deployed, so a failure leaves the bus half-started: topology stays deployed, the
    /// publish loop runs, and consume loops of endpoints started before the failing one keep running until
    /// StopAsync. Invert these assertions once the validation moves before the started flag is set.
    /// </summary>
    [Fact]
    public async Task StartAsync_ConsumerOrderingUnsupportedByTransport_ThrowsAfterBusMarkedStarted()
    {
        IConsumerOrderingConfiguration ordering = Substitute.For<IConsumerOrderingConfiguration>();
        ordering.Strategy.Returns(ConsumerOrderingStrategy.Auto);

        Harness h = CreateHarness(
            [Binding("ordering-queue", consumers: [Consumer()], ordering: ordering)],
            topology: new TopologyDeclaration(),
            capabilities: TransportCapabilities.Sessions);

        try
        {
            Func<Task> first = () => h.Control.StartAsync(TestContext.Current.CancellationToken);
            await first.Should().ThrowAsync<BareWireConfigurationException>();

            // The started flag was already set before the endpoint loop validated the ordering configuration.
            Func<Task> second = () => h.Control.StartAsync(TestContext.Current.CancellationToken);
            await second.Should().ThrowAsync<InvalidOperationException>();

            // Consume tasks are settled by StopAsync before asserting that the failing endpoint never consumed.
            await h.Control.StopAsync(TestContext.Current.CancellationToken);
            AdapterMethodCalls(h.Adapter).Should().Equal("DeployTopologyAsync");
        }
        finally
        {
            await CleanupAsync(h);
        }
    }
}
