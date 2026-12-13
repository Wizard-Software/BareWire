using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using System.Reflection;
using AwesomeAssertions;
using BareWire.Abstractions;
using BareWire.Abstractions.Configuration;
using BareWire.Abstractions.Exceptions;
using BareWire.Abstractions.Serialization;
using BareWire.Abstractions.Transport;
using BareWire.Transport.RabbitMQ;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;

namespace BareWire.UnitTests.Transport.RabbitMq;

public sealed class RabbitMqServiceCollectionExtensionsTests
{
    [Fact]
    public async Task AddBareWireRabbitMq_RegistersITransportAdapter()
    {
        // Arrange
        var services = new ServiceCollection();
        services.AddLogging();

        // Act
        services.AddBareWireRabbitMq(rmq =>
        {
            rmq.Host("amqp://guest:guest@localhost:5672/");
        });

        // Assert
        await using var provider = services.BuildServiceProvider();
        var adapter = provider.GetService<ITransportAdapter>();
        adapter.Should().NotBeNull();
        adapter.Should().BeOfType<RabbitMqTransportAdapter>();
    }

    [Fact]
    public void AddBareWireRabbitMq_CalledTwice_ThrowsConfigurationException()
    {
        // Arrange
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddBareWireRabbitMq(rmq => rmq.Host("amqp://first@localhost:5672/"));

        // Act
        Action act = () => services.AddBareWireRabbitMq(rmq => rmq.Host("amqp://second@localhost:5672/"));

        // Assert
        act.Should().Throw<BareWireConfigurationException>().Which.Message.Should().Contain("already called");
        services.Where(d => d.ServiceType == typeof(RabbitMqTransportOptions)).Should().ContainSingle();
    }

    [Fact]
    public void AddBareWireRabbitMq_NullServices_ThrowsArgumentNullException()
    {
        // Act
        Action act = () => BareWire.Transport.RabbitMQ.ServiceCollectionExtensions.AddBareWireRabbitMq(null!, _ => { });

        // Assert
        act.Should().Throw<ArgumentNullException>()
            .Which.ParamName.Should().Be("services");
    }

    [Fact]
    public void AddBareWireRabbitMq_NullConfigure_ThrowsArgumentNullException()
    {
        // Arrange
        var services = new ServiceCollection();

        // Act
        Action act = () => services.AddBareWireRabbitMq(null!);

        // Assert
        act.Should().Throw<ArgumentNullException>()
            .Which.ParamName.Should().Be("configure");
    }

    [Fact]
    public void AddBareWireRabbitMq_QueueWithDlx_SetsHasDeadLetterExchange()
    {
        // Arrange
        var services = new ServiceCollection();
        services.AddLogging();

        // Act
        services.AddBareWireRabbitMq(rmq =>
        {
            rmq.Host("amqp://guest:guest@localhost:5672/");
            rmq.ConfigureTopology(t =>
            {
                t.DeclareExchange("events", ExchangeType.Fanout, durable: true);
                t.DeclareQueue("orders", durable: true, arguments:
                    new Dictionary<string, object> { ["x-dead-letter-exchange"] = "orders.dlx" });
                t.BindExchangeToQueue("events", "orders", routingKey: "#");
            });
            rmq.ReceiveEndpoint("orders", e =>
            {
                e.Consumer<DummyConsumer, DummyMessage>();
            });
        });

        // Assert
        using var provider = services.BuildServiceProvider();
        var bindings = provider.GetRequiredService<IReadOnlyList<EndpointBinding>>();
        bindings.Should().ContainSingle()
            .Which.HasDeadLetterExchange.Should().BeTrue();
    }

    [Fact]
    public void AddBareWireRabbitMq_QueueWithoutDlx_HasDeadLetterExchangeIsFalse()
    {
        // Arrange
        var services = new ServiceCollection();
        services.AddLogging();

        // Act
        services.AddBareWireRabbitMq(rmq =>
        {
            rmq.Host("amqp://guest:guest@localhost:5672/");
            rmq.ConfigureTopology(t =>
            {
                t.DeclareExchange("events", ExchangeType.Fanout, durable: true);
                t.DeclareQueue("orders", durable: true);
                t.BindExchangeToQueue("events", "orders", routingKey: "#");
            });
            rmq.ReceiveEndpoint("orders", e =>
            {
                e.Consumer<DummyConsumer, DummyMessage>();
            });
        });

        // Assert
        using var provider = services.BuildServiceProvider();
        var bindings = provider.GetRequiredService<IReadOnlyList<EndpointBinding>>();
        bindings.Should().ContainSingle()
            .Which.HasDeadLetterExchange.Should().BeFalse();
    }

    [Fact]
    public void AddBareWireRabbitMq_NoTopologyConfigured_HasDeadLetterExchangeIsFalse()
    {
        // Arrange
        var services = new ServiceCollection();
        services.AddLogging();

        // Act
        services.AddBareWireRabbitMq(rmq =>
        {
            rmq.Host("amqp://guest:guest@localhost:5672/");
            rmq.ReceiveEndpoint("orders", e =>
            {
                e.Consumer<DummyConsumer, DummyMessage>();
            });
        });

        // Assert
        using var provider = services.BuildServiceProvider();
        var bindings = provider.GetRequiredService<IReadOnlyList<EndpointBinding>>();
        bindings.Should().ContainSingle()
            .Which.HasDeadLetterExchange.Should().BeFalse();
    }

    [Fact]
    public async Task AddBareWireRabbitMq_WithMeterFactory_RequestClientCreatesDroppedAsLateCounter()
    {
        // Arrange
        using var meter = new Meter("BareWire");
        IMeterFactory meterFactory = Substitute.For<IMeterFactory>();
        meterFactory.Create(Arg.Any<MeterOptions>()).Returns(meter);

        // Other tests create their own "BareWire" meters in parallel: filter by reference.
        var published = new ConcurrentQueue<string>();
        using var listener = new MeterListener
        {
            InstrumentPublished = (instrument, _) =>
            {
                if (ReferenceEquals(instrument.Meter, meter))
                {
                    published.Enqueue(instrument.Name);
                }
            },
        };
        listener.Start();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(meterFactory);
        services.AddSingleton(Substitute.For<ISerializerResolver>());
        services.AddSingleton(Substitute.For<IDeserializerResolver>());
        services.AddBareWireRabbitMq(rmq => rmq.Host("amqp://guest:guest@localhost:5672/"));
        await using ServiceProvider provider = services.BuildServiceProvider();

        var factory = (RabbitMqRequestClientFactory)provider.GetRequiredService<IRequestClientFactory>();
        // The factory connects lazily: inject an open connection so the test needs no broker.
        typeof(RabbitMqRequestClientFactory)
            .GetField("_connection", BindingFlags.NonPublic | BindingFlags.Instance)!
            .SetValue(factory, CreateOpenConnection());

        // Act
        await using IRequestClient<DummyMessage> client =
            await factory.CreateRequestClientAsync<DummyMessage>(TestContext.Current.CancellationToken);

        // Assert
        published.Should().Contain("barewire.responses.dropped_as_late");
        meterFactory.Received().Create(Arg.Is<MeterOptions>(o => o.Name == "BareWire"));
    }

    private static RabbitMQ.Client.IConnection CreateOpenConnection()
    {
        RabbitMQ.Client.IChannel channel = Substitute.For<RabbitMQ.Client.IChannel>();
        channel
            .QueueDeclareAsync(
                queue: Arg.Any<string>(),
                durable: Arg.Any<bool>(),
                exclusive: Arg.Any<bool>(),
                autoDelete: Arg.Any<bool>(),
                arguments: Arg.Any<IDictionary<string, object?>?>(),
                cancellationToken: Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(new RabbitMQ.Client.QueueDeclareOk("amq.gen-test-queue", 0, 0)));
        channel
            .BasicConsumeAsync(
                queue: Arg.Any<string>(),
                autoAck: Arg.Any<bool>(),
                consumerTag: Arg.Any<string>(),
                noLocal: Arg.Any<bool>(),
                exclusive: Arg.Any<bool>(),
                arguments: Arg.Any<IDictionary<string, object?>?>(),
                consumer: Arg.Any<RabbitMQ.Client.IAsyncBasicConsumer>(),
                cancellationToken: Arg.Any<CancellationToken>())
            .Returns(Task.FromResult("consumer-tag"));

        RabbitMQ.Client.IConnection connection = Substitute.For<RabbitMQ.Client.IConnection>();
        connection.IsOpen.Returns(true);
        connection
            .CreateChannelAsync(
                Arg.Any<RabbitMQ.Client.CreateChannelOptions?>(),
                Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(channel));
        return connection;
    }

    private sealed record DummyMessage(string Id);

    private sealed class DummyConsumer : BareWire.Abstractions.IConsumer<DummyMessage>
    {
        public Task ConsumeAsync(BareWire.Abstractions.ConsumeContext<DummyMessage> context)
            => Task.CompletedTask;
    }
}
