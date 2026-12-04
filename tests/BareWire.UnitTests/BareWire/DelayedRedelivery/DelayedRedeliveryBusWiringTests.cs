using System.Buffers;
using System.Collections.Concurrent;
using System.Threading.Channels;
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
using BareWire.Serialization.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Xunit;

namespace BareWire.UnitTests.Core.DelayedRedelivery;

/// <summary>
/// Bus-level wiring of delayed redelivery: <see cref="BareWireBusControl.StartAsync"/> must hand each endpoint
/// runner the validated policy of its own binding, so a failing consumer reaches the transport's redelivery seam.
/// </summary>
public sealed class DelayedRedeliveryBusWiringTests
{
    private static readonly TimeSpan EndpointInterval = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan OtherEndpointInterval = TimeSpan.FromMinutes(7);

    private sealed record RedeliveryCall(string MessageId, int Level, TimeSpan Delay);

    private sealed class FailingRawConsumer : IRawConsumer
    {
        public Task ConsumeAsync(RawConsumeContext context) => throw new InvalidOperationException("consumer-failure");
    }

    [Fact]
    public async Task StartAsync_ConsumerFails_RedeliverAsyncReceivesTheEndpointPolicy()
    {
        int configureCalls = 0;
        await using Harness h = Harness.Create(
        [
            new EndpointBinding
            {
                EndpointName = "orders",
                RawConsumers = [typeof(FailingRawConsumer)],
                ConfigureDelayedRedelivery = r =>
                {
                    Interlocked.Increment(ref configureCalls);
                    r.Intervals(EndpointInterval);
                },
            },
        ]);
        await h.Control.StartAsync(TestContext.Current.CancellationToken);

        await h.WriteAsync("m-1");
        RedeliveryCall call = await h.NextRedeliveryAsync();

        call.Level.Should().Be(1);
        call.Delay.Should().Be(EndpointInterval);
        configureCalls.Should().Be(1, "the validated policy instance is handed to the runner, never materialized twice");
    }

    [Fact]
    public async Task StartAsync_BindingWithoutConsumersBeforeTheEndpoint_PolicyIndexStaysAlignedWithBinding()
    {
        await using Harness h = Harness.Create(
        [
            // Skipped by the start loop (nothing to consume): its policy must not shift onto the next binding.
            new EndpointBinding
            {
                EndpointName = "idle",
                ConfigureDelayedRedelivery = r => r.Intervals(OtherEndpointInterval),
            },
            new EndpointBinding
            {
                EndpointName = "orders",
                RawConsumers = [typeof(FailingRawConsumer)],
                ConfigureDelayedRedelivery = r => r.Intervals(EndpointInterval),
            },
        ]);
        await h.Control.StartAsync(TestContext.Current.CancellationToken);

        await h.WriteAsync("m-1");
        RedeliveryCall call = await h.NextRedeliveryAsync();

        call.Delay.Should().Be(EndpointInterval);
    }

    [Fact]
    public async Task StartAsync_EndpointWithoutDelayedRedelivery_NeverReachesTheRedeliverySeam()
    {
        await using Harness h = Harness.Create(
            [new EndpointBinding { EndpointName = "orders", RawConsumers = [typeof(FailingRawConsumer)] }]);
        await h.Control.StartAsync(TestContext.Current.CancellationToken);

        await h.WriteAsync("m-1");
        await h.FirstSettlementAsync();

        h.Redeliveries.Should().BeEmpty();
    }

    private sealed class Harness : IAsyncDisposable
    {
        private readonly Channel<InboundMessage> _channel =
            Channel.CreateBounded<InboundMessage>(new BoundedChannelOptions(16) { SingleWriter = true });
        private readonly ConcurrentQueue<RedeliveryCall> _redeliveries = new();
        private readonly SemaphoreSlim _redelivered = new(0);
        private readonly TaskCompletionSource _settled = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly ServiceProvider _provider;

        private Harness(IReadOnlyList<EndpointBinding> bindings)
        {
            var services = new ServiceCollection();
            services.AddScoped<FailingRawConsumer>();
            _provider = services.BuildServiceProvider();

            ITransportAdapter adapter = Substitute.For<ITransportAdapter, IDelayedRedeliveryTransport>();
            adapter.TransportName.Returns("bus-wiring-test");
            adapter.Capabilities.Returns(TransportCapabilities.DelayedRedelivery);
            var transport = (IDelayedRedeliveryTransport)adapter;
            transport.MaxDelay.Returns(TimeSpan.FromDays(1));
#pragma warning disable CA2012 // The substitute's configuration call is not an awaited ValueTask.
            transport.RedeliverAsync(default!, default, default, default).ReturnsForAnyArgs(ci =>
            {
                _redeliveries.Enqueue(new RedeliveryCall(
                    ci.ArgAt<InboundMessage>(0).MessageId, ci.ArgAt<int>(1), ci.ArgAt<TimeSpan>(2)));
                _redelivered.Release();
                return default(ValueTask);
            });
#pragma warning restore CA2012
            adapter.DeployTopologyAsync(Arg.Any<TopologyDeclaration>(), Arg.Any<CancellationToken>())
                .Returns(Task.CompletedTask);
            adapter.ConsumeAsync(Arg.Any<string>(), Arg.Any<FlowControlOptions>(), Arg.Any<CancellationToken>())
                .Returns(ci => ci.ArgAt<string>(0) == "orders"
                    ? _channel.Reader.ReadAllAsync(ci.ArgAt<CancellationToken>(2))
                    : Empty(ci.ArgAt<CancellationToken>(2)));
            adapter.SettleAsync(Arg.Any<SettlementAction>(), Arg.Any<InboundMessage>(), Arg.Any<CancellationToken>())
                .Returns(_ =>
                {
                    _settled.TrySetResult();
                    return Task.CompletedTask;
                });

            IMessageSerializer serializer = Substitute.For<IMessageSerializer>();
            serializer.ContentType.Returns("application/json");
            IDeserializerResolver resolver = Substitute.For<IDeserializerResolver>();
            FlowController flowController = new(NullLogger<FlowController>.Instance);
            MessagePipeline pipeline = new(
                new MiddlewareChain([]), resolver, NullLogger<MessagePipeline>.Instance, new NullInstrumentation());
            BareWireBus bus = new(
                adapter,
                new DefaultSerializerResolver(serializer),
                pipeline,
                flowController,
                new PublishFlowControlOptions(),
                NullLogger<BareWireBus>.Instance,
                new NullInstrumentation());
            BusConfigurator configurator = new() { HasInMemoryTransport = true };

            Control = new BareWireBusControl(
                bus,
                adapter,
                flowController,
                configurator,
                NullLogger<BareWireBusControl>.Instance,
                topology: null,
                bindings,
                resolver,
                _provider.GetRequiredService<IServiceScopeFactory>(),
                new NullInstrumentation(),
                NullLoggerFactory.Instance,
                sagaDispatchers: [],
                shutdownOptions: new BusShutdownOptions { DrainTimeout = TimeSpan.FromMilliseconds(50) },
                delayedRedeliveryConstraints: []);
        }

        internal BareWireBusControl Control { get; }

        internal RedeliveryCall[] Redeliveries => [.. _redeliveries];

        internal static Harness Create(IReadOnlyList<EndpointBinding> bindings) => new(bindings);

        internal ValueTask WriteAsync(string messageId) =>
            _channel.Writer.WriteAsync(
                new InboundMessage(messageId, new Dictionary<string, string>(), ReadOnlySequence<byte>.Empty, 1UL),
                TestContext.Current.CancellationToken);

        internal async Task<RedeliveryCall> NextRedeliveryAsync()
        {
            await _redelivered.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
            return _redeliveries.First();
        }

        internal Task FirstSettlementAsync() =>
            _settled.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);

        public async ValueTask DisposeAsync()
        {
            _channel.Writer.TryComplete();
            await Control.StopAsync(CancellationToken.None);
            await Control.DisposeAsync();
            await _provider.DisposeAsync();
        }

        private static async IAsyncEnumerable<InboundMessage> Empty(
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
        {
            await Task.CompletedTask.ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            yield break;
        }
    }
}
