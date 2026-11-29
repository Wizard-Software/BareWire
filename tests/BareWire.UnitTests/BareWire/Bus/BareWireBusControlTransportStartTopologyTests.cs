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
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Xunit;

namespace BareWire.UnitTests.Core.Bus;

/// <summary>
/// Guards what the bus control puts into the start context it hands to the transport start hook: the topology it
/// is about to deploy and the delayed-redelivery schedule of every endpoint that uses the feature.
/// </summary>
public sealed class BareWireBusControlTransportStartTopologyTests
{
    private sealed record Harness(BareWireBusControl Control, ITransportAdapter Adapter, ITransportStartHook? Hook);

    private static async IAsyncEnumerable<InboundMessage> EmptyConsumeAsync(
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await Task.CompletedTask.ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        yield break;
    }

    private static Harness CreateHarness(
        IReadOnlyList<EndpointBinding> bindings,
        bool withStartHook = true,
        TopologyDeclaration? topology = null,
        Action<ITransportStartHook>? configureHook = null)
    {
        ITransportAdapter adapter = withStartHook
            ? Substitute.For<ITransportAdapter, IDelayedRedeliveryTransport, ITransportStartHook>()
            : Substitute.For<ITransportAdapter, IDelayedRedeliveryTransport>();
        adapter.TransportName.Returns("start-hook-test");
        adapter.Capabilities.Returns(TransportCapabilities.DelayedRedelivery);
        ((IDelayedRedeliveryTransport)adapter).MaxDelay.Returns(TimeSpan.FromDays(1));
        adapter.DeployTopologyAsync(Arg.Any<TopologyDeclaration>(), Arg.Any<CancellationToken>())
               .Returns(Task.CompletedTask);
        adapter.ConsumeAsync(Arg.Any<string>(), Arg.Any<FlowControlOptions>(), Arg.Any<CancellationToken>())
               .Returns(callInfo => EmptyConsumeAsync(callInfo.ArgAt<CancellationToken>(2)));

        ITransportStartHook? hook = withStartHook ? (ITransportStartHook)adapter : null;
        if (hook is not null)
        {
            hook.OnBusStartingAsync(Arg.Any<TransportStartContext>(), Arg.Any<CancellationToken>())
                .Returns(Task.CompletedTask);
            configureHook?.Invoke(hook);
        }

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

        BareWireBusControl control = new(
            bus,
            adapter,
            flowController,
            configurator,
            NullLogger<BareWireBusControl>.Instance,
            topology,
            bindings,
            resolver,
            scopeFactory,
            new NullInstrumentation(),
            NullLoggerFactory.Instance,
            sagaDispatchers: [],
            shutdownOptions: new BusShutdownOptions { DrainTimeout = TimeSpan.FromMilliseconds(50) });

        return new Harness(control, adapter, hook);
    }

    private static EndpointBinding Binding(
        string name,
        bool withConsumer,
        Action<IDelayedRedeliveryConfigurator>? delayedRedelivery = null) => new()
    {
        EndpointName = name,
        ConfigureDelayedRedelivery = delayedRedelivery,
        Consumers = withConsumer ? [new ConsumerRegistration(typeof(RegionEuConsumer), typeof(TransferInitiated))] : [],
    };

    private static Action<IDelayedRedeliveryConfigurator> OneAndFiveMinutes() =>
        r => r.Intervals(TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(5));

    private static Harness CreateCapturingHarness(
        IReadOnlyList<EndpointBinding> bindings,
        TopologyDeclaration? topology,
        out Func<TransportStartContext?> captured)
    {
        TransportStartContext? context = null;
        Harness h = CreateHarness(
            bindings,
            topology: topology,
            configureHook: hook => hook.OnBusStartingAsync(
                    Arg.Do<TransportStartContext>(c => context = c), Arg.Any<CancellationToken>())
                .Returns(Task.CompletedTask));
        captured = () => context;
        return h;
    }

    [Fact]
    public async Task StartAsync_WhenTopologyRegistered_PassesTopologyInStartContext()
    {
        TopologyDeclaration topology = new();
        Harness h = CreateCapturingHarness(
            [Binding("orders", withConsumer: true)], topology, out Func<TransportStartContext?> captured);

        await h.Control.StartAsync(TestContext.Current.CancellationToken);

        captured().Should().NotBeNull();
        captured()!.Topology.Should().BeSameAs(topology);

        await h.Control.StopAsync(TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task StartAsync_WhenNoTopologyRegistered_PassesNullTopologyInStartContext()
    {
        Harness h = CreateCapturingHarness(
            [Binding("orders", withConsumer: true)], topology: null, out Func<TransportStartContext?> captured);

        await h.Control.StartAsync(TestContext.Current.CancellationToken);

        captured().Should().NotBeNull();
        captured()!.Topology.Should().BeNull();

        await h.Control.StopAsync(TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task StartAsync_WhenEndpointUsesDelayedRedelivery_PassesScheduleInStartContext()
    {
        Harness h = CreateCapturingHarness(
            [Binding("orders", withConsumer: true, OneAndFiveMinutes())],
            new TopologyDeclaration(),
            out Func<TransportStartContext?> captured);

        await h.Control.StartAsync(TestContext.Current.CancellationToken);

        captured().Should().NotBeNull();
        captured()!.DelayedRedeliverySchedules.Should().NotBeNull();
        captured()!.DelayedRedeliverySchedules!["orders"].Should()
            .Equal(TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(5));

        await h.Control.StopAsync(TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task StartAsync_WhenNoEndpointUsesDelayedRedelivery_PassesEmptyNonNullSchedules()
    {
        Harness h = CreateCapturingHarness(
            [Binding("orders", withConsumer: true)], new TopologyDeclaration(), out Func<TransportStartContext?> captured);

        await h.Control.StartAsync(TestContext.Current.CancellationToken);

        captured().Should().NotBeNull();
        captured()!.DelayedRedeliverySchedules.Should().NotBeNull().And.BeEmpty();

        await h.Control.StopAsync(TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task StartAsync_WhenEndpointWithoutConsumersUsesDelayedRedelivery_OmitsItFromSchedules()
    {
        Harness h = CreateCapturingHarness(
            [
                Binding("idle", withConsumer: false, OneAndFiveMinutes()),
                Binding("plain", withConsumer: true),
            ],
            new TopologyDeclaration(),
            out Func<TransportStartContext?> captured);

        await h.Control.StartAsync(TestContext.Current.CancellationToken);

        captured()!.DelayedRedeliverySchedules.Should().BeEmpty();

        await h.Control.StopAsync(TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task StartAsync_WhenTwoBindingsShareEndpointNameWithDifferentSchedules_ThrowsAndLeavesBusNotStarted()
    {
        Harness h = CreateHarness(
        [
            Binding("orders", withConsumer: true, OneAndFiveMinutes()),
            Binding("orders", withConsumer: true, r => r.Intervals(TimeSpan.FromMinutes(2))),
        ]);

        Func<Task> act = () => h.Control.StartAsync(TestContext.Current.CancellationToken);

        (await act.Should().ThrowAsync<BareWireConfigurationException>())
            .Which.OptionName.Should().Be("orders.DelayedRedelivery.Intervals");
        await h.Hook!.DidNotReceive().OnBusStartingAsync(Arg.Any<TransportStartContext>(), Arg.Any<CancellationToken>());
    }
}
