#pragma warning disable CA2012 // NSubstitute .Returns()/Received on ValueTask is a known false positive
using System.Collections.Concurrent;
using System.Text;
using AwesomeAssertions;
using BareWire.Abstractions;
using BareWire.Abstractions.Configuration;
using BareWire.Abstractions.Exceptions;
using BareWire.Abstractions.Serialization;
using BareWire.Abstractions.Topology;
using BareWire.Bus;
using BareWire.Configuration;
using BareWire.FlowControl;
using BareWire.Pipeline;
using BareWire.Serialization;
using BareWire.Transport.RabbitMQ;
using BareWire.Transport.RabbitMQ.Configuration;
using BareWire.Transport.RabbitMQ.Topology;
using BareWire.UnitTests.Transport.InMemory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using RabbitMQ.Client;
using Xunit;

namespace BareWire.UnitTests.Transport.RabbitMq;

/// <summary>
/// End to end through <see cref="BareWireBusControl.StartAsync"/> with the real RabbitMQ adapter: a receive endpoint
/// that uses delayed redelivery without a matching <c>DeclareDelayedRedelivery</c> fails the bus start with a
/// configuration error before any connection opens, and a matching declaration starts without asking the broker.
/// </summary>
public sealed class RabbitMqBusStartTopologyValidationTests
{
    private static readonly TimeSpan OneMinute = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan Guard = TimeSpan.FromSeconds(10);

    private sealed class NoopRawConsumer : IRawConsumer
    {
        public Task ConsumeAsync(RawConsumeContext context) => Task.CompletedTask;
    }

    private sealed class Harness : IAsyncDisposable
    {
        private readonly ServiceProvider _provider;
        private int _connectionsOpened;
        private int _probeCalls;

        internal Harness(bool declareDelayedRedelivery)
        {
            var configurator = new RabbitMqConfigurator();
            configurator.Host("amqp://guest:guest@localhost:5672/");
            if (declareDelayedRedelivery)
            {
                configurator.ConfigureTopology(t => t.DeclareDelayedRedelivery("orders", OneMinute));
            }

            RabbitMqTransportOptions options = configurator.Build();
            Adapter = new RabbitMqTransportAdapter(
                options, new CapturingLogger<RabbitMqTransportAdapter>(), timeProvider: new FakeTimeProvider())
            {
                CreateConnection = (_, _) =>
                {
                    Interlocked.Increment(ref _connectionsOpened);
                    return Task.FromResult(NewConnection());
                },
                QueueExistsAsync = (_, _, _) =>
                {
                    Interlocked.Increment(ref _probeCalls);
                    return Task.FromResult(true);
                },
            };

            var services = new ServiceCollection();
            services.AddScoped<NoopRawConsumer>();
            _provider = services.BuildServiceProvider();

            IMessageSerializer serializer = Substitute.For<IMessageSerializer>();
            serializer.ContentType.Returns("application/json");
            IDeserializerResolver resolver = Substitute.For<IDeserializerResolver>();
            FlowController flowController = new(NullLogger<FlowController>.Instance);
            MessagePipeline pipeline = new(
                new MiddlewareChain([]), resolver, NullLogger<MessagePipeline>.Instance, new NullInstrumentation());
            BareWireBus bus = new(
                Adapter,
                new DefaultSerializerResolver(serializer),
                pipeline,
                flowController,
                new PublishFlowControlOptions(),
                NullLogger<BareWireBus>.Instance,
                new NullInstrumentation());

            EndpointBinding[] bindings =
            [
                new EndpointBinding
                {
                    EndpointName = "orders",
                    RawConsumers = [typeof(NoopRawConsumer)],
                    ConfigureDelayedRedelivery = r => r.Intervals(OneMinute),
                },
            ];

            Control = new BareWireBusControl(
                bus,
                Adapter,
                flowController,
                new BusConfigurator { HasInMemoryTransport = true },
                NullLogger<BareWireBusControl>.Instance,
                options.Topology,
                bindings,
                resolver,
                _provider.GetRequiredService<IServiceScopeFactory>(),
                new NullInstrumentation(),
                NullLoggerFactory.Instance,
                sagaDispatchers: [],
                shutdownOptions: new BusShutdownOptions { DrainTimeout = TimeSpan.FromMilliseconds(50) },
                delayedRedeliveryConstraints: []);
        }

        internal RabbitMqTransportAdapter Adapter { get; }

        internal BareWireBusControl Control { get; }

        internal int ConnectionsOpened => Volatile.Read(ref _connectionsOpened);

        internal int ProbeCalls => Volatile.Read(ref _probeCalls);

        private static IConnection NewConnection()
        {
            IChannel channel = Substitute.For<IChannel>();
            channel.IsOpen.Returns(true);
            channel.ChannelNumber.Returns(1);
            channel.QueueDeclareAsync(
                    Arg.Any<string>(), Arg.Any<bool>(), Arg.Any<bool>(), Arg.Any<bool>(),
                    Arg.Any<IDictionary<string, object?>?>(), Arg.Any<bool>(), Arg.Any<bool>(),
                    Arg.Any<CancellationToken>())
                .Returns(call => Task.FromResult(new QueueDeclareOk(call.ArgAt<string>(0), 0, 0)));
            channel.BasicConsumeAsync(
                    Arg.Any<string>(), Arg.Any<bool>(), Arg.Any<string>(), Arg.Any<bool>(), Arg.Any<bool>(),
                    Arg.Any<IDictionary<string, object?>?>(), Arg.Any<IAsyncBasicConsumer>(),
                    Arg.Any<CancellationToken>())
                .Returns(Task.FromResult("consumer-tag"));
            channel.CloseAsync(Arg.Any<ushort>(), Arg.Any<string>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
                .Returns(Task.CompletedTask);
            channel.DisposeAsync().Returns(_ => ValueTask.CompletedTask);

            IConnection connection = Substitute.For<IConnection>();
            connection.IsOpen.Returns(true);
            connection.Endpoint.Returns(new AmqpTcpEndpoint("localhost", 5672));
            connection.ServerProperties.Returns(
                new Dictionary<string, object?> { ["version"] = Encoding.UTF8.GetBytes("4.4.0") });
            connection.CreateChannelAsync(Arg.Any<CreateChannelOptions?>(), Arg.Any<CancellationToken>())
                .Returns(Task.FromResult(channel));
            connection.CloseAsync(
                    Arg.Any<ushort>(), Arg.Any<string>(), Arg.Any<TimeSpan>(), Arg.Any<bool>(),
                    Arg.Any<CancellationToken>())
                .Returns(Task.CompletedTask);
            connection.DisposeAsync().Returns(_ => ValueTask.CompletedTask);
            return connection;
        }

        public async ValueTask DisposeAsync()
        {
            await Control.StopAsync(CancellationToken.None);
            await Control.DisposeAsync();
            await Adapter.DisposeAsync();
            await _provider.DisposeAsync();
        }
    }

    [Fact]
    public async Task StartAsync_WhenEndpointUsesDelayedRedeliveryWithoutDeclaration_ThrowsConfigurationException()
    {
        await using Harness h = new(declareDelayedRedelivery: false);

        Func<Task> act = () => h.Control.StartAsync(TestContext.Current.CancellationToken).WaitAsync(Guard);

        BareWireConfigurationException ex = (await act.Should().ThrowAsync<BareWireConfigurationException>()).Which;
        ex.OptionName.Should().Be("orders.DelayedRedelivery");
        h.ConnectionsOpened.Should().Be(0, "the configuration error is found before any connection opens");

        // The bus did not start: a second attempt fails the same way instead of "already started".
        await act.Should().ThrowAsync<BareWireConfigurationException>();
    }

    [Fact]
    public async Task StartAsync_WhenDeclarationMatchesSchedule_StartsWithoutAskingTheBroker()
    {
        await using Harness h = new(declareDelayedRedelivery: true);

        await h.Control.StartAsync(TestContext.Current.CancellationToken).WaitAsync(Guard);

        h.ProbeCalls.Should().Be(0, "the bus deploys the level queues itself, so nothing is probed passively");
        h.ConnectionsOpened.Should().BeGreaterThanOrEqualTo(2);
    }
}
