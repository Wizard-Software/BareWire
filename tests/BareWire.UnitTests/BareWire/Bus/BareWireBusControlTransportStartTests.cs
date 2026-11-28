using System.Runtime.CompilerServices;
using AwesomeAssertions;
using BareWire.Abstractions;
using BareWire.Abstractions.Configuration;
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
/// Guards the transport start hook the bus control calls from <see cref="BareWireBusControl.StartAsync"/>: it runs
/// before topology deployment, it receives the start requirements of the configured endpoints, and a failure leaves
/// the bus not started.
/// </summary>
public sealed class BareWireBusControlTransportStartTests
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
        bool withTopology = true,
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
            withTopology ? new TopologyDeclaration() : null,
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

    private static Action<IDelayedRedeliveryConfigurator> OneMinute() => r => r.Intervals(TimeSpan.FromMinutes(1));

    [Fact]
    public async Task StartAsync_WhenAdapterImplementsStartHook_InvokesHookBeforeTopologyDeployment()
    {
        Harness h = CreateHarness([Binding("orders", withConsumer: true)]);

        await h.Control.StartAsync(TestContext.Current.CancellationToken);

        Received.InOrder(() =>
        {
            h.Hook!.OnBusStartingAsync(Arg.Any<TransportStartContext>(), Arg.Any<CancellationToken>());
            h.Adapter.DeployTopologyAsync(Arg.Any<TopologyDeclaration>(), Arg.Any<CancellationToken>());
        });

        await h.Control.StopAsync(TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task StartAsync_WhenEndpointWithConsumerUsesDelayedRedelivery_PassesFailFastContext()
    {
        TransportStartContext? captured = null;
        Harness h = CreateHarness(
            [Binding("orders", withConsumer: true, OneMinute())],
            configureHook: hook => hook.OnBusStartingAsync(
                    Arg.Do<TransportStartContext>(c => captured = c), Arg.Any<CancellationToken>())
                .Returns(Task.CompletedTask));

        await h.Control.StartAsync(TestContext.Current.CancellationToken);

        captured.Should().NotBeNull();
        captured!.FailFastRequired.Should().BeTrue();
        captured.DelayedRedeliveryEndpoints.Should().Equal("orders");

        await h.Control.StopAsync(TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task StartAsync_WhenNoEndpointUsesDelayedRedelivery_PassesContextWithoutFailFast()
    {
        TransportStartContext? captured = null;
        Harness h = CreateHarness(
            [Binding("orders", withConsumer: true)],
            configureHook: hook => hook.OnBusStartingAsync(
                    Arg.Do<TransportStartContext>(c => captured = c), Arg.Any<CancellationToken>())
                .Returns(Task.CompletedTask));

        await h.Control.StartAsync(TestContext.Current.CancellationToken);

        captured.Should().NotBeNull();
        captured!.FailFastRequired.Should().BeFalse();
        captured.DelayedRedeliveryEndpoints.Should().BeEmpty();

        await h.Control.StopAsync(TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task StartAsync_WhenDelayedRedeliveryEndpointHasNoConsumers_PassesContextWithoutFailFast()
    {
        TransportStartContext? captured = null;

        // The endpoint without consumers is skipped by the endpoint start loop, so its runner never starts.
        Harness h = CreateHarness(
            [
                Binding("idle", withConsumer: false, OneMinute()),
                Binding("plain", withConsumer: true),
            ],
            configureHook: hook => hook.OnBusStartingAsync(
                    Arg.Do<TransportStartContext>(c => captured = c), Arg.Any<CancellationToken>())
                .Returns(Task.CompletedTask));

        await h.Control.StartAsync(TestContext.Current.CancellationToken);

        captured.Should().NotBeNull();
        captured!.FailFastRequired.Should().BeFalse();
        captured.DelayedRedeliveryEndpoints.Should().BeEmpty();

        await h.Control.StopAsync(TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task StartAsync_WhenStartHookThrows_PropagatesAndLeavesBusNotStarted()
    {
        int calls = 0;
        Harness h = CreateHarness(
            [Binding("orders", withConsumer: true)],
            configureHook: hook => hook.OnBusStartingAsync(Arg.Any<TransportStartContext>(), Arg.Any<CancellationToken>())
                .Returns(_ => ++calls == 1
                    ? Task.FromException(new InvalidOperationException("broker down"))
                    : Task.CompletedTask));

        Func<Task> first = () => h.Control.StartAsync(TestContext.Current.CancellationToken);

        (await first.Should().ThrowAsync<InvalidOperationException>()).Which.Message.Should().Be("broker down");
        await h.Adapter.DidNotReceive().DeployTopologyAsync(
            Arg.Any<TopologyDeclaration>(), Arg.Any<CancellationToken>());
        h.Adapter.DidNotReceive().ConsumeAsync(
            Arg.Any<string>(), Arg.Any<FlowControlOptions>(), Arg.Any<CancellationToken>());

        // Must not throw "Bus is already started".
        await h.Control.StartAsync(TestContext.Current.CancellationToken);

        await h.Hook!.Received(2).OnBusStartingAsync(Arg.Any<TransportStartContext>(), Arg.Any<CancellationToken>());

        await h.Control.StopAsync(TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task StartAsync_WhenAdapterHasNoStartHook_StartsAndDeploysTopology()
    {
        Harness h = CreateHarness([Binding("orders", withConsumer: true)], withStartHook: false);

        await h.Control.StartAsync(TestContext.Current.CancellationToken);

        await h.Adapter.Received(1).DeployTopologyAsync(
            Arg.Any<TopologyDeclaration>(), Arg.Any<CancellationToken>());

        await h.Control.StopAsync(TestContext.Current.CancellationToken);
    }
}
