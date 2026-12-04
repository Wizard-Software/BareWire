using AwesomeAssertions;
using BareWire.Abstractions;
using BareWire.Abstractions.Configuration;
using BareWire.Abstractions.Exceptions;
using BareWire.Abstractions.Topology;
using BareWire.Transport.RabbitMQ;
using BareWire.Transport.RabbitMQ.Configuration;
using BareWire.Transport.RabbitMQ.Topology;

namespace BareWire.UnitTests.Transport.RabbitMq;

/// <summary>
/// The name guard keeps the delayed-redelivery level queues private to the transport: no receive endpoint, queue
/// declaration or binding may reuse a level queue name, which would let another party feed or drain a level queue.
/// </summary>
public sealed class DelayedRedeliveryNameGuardTests
{
    private const string LevelQueue = "orders.delayed-redelivery.1m";

    private sealed record StubMessage;

    private sealed class StubConsumer : IConsumer<StubMessage>
    {
        public Task ConsumeAsync(ConsumeContext<StubMessage> context) => Task.CompletedTask;
    }

    private sealed record OtherMessage;

    private static RabbitMqConfigurator CreateConfigurator(bool declareDelayedRedelivery = true)
    {
        var configurator = new RabbitMqConfigurator();
        configurator.Host("amqp://guest:guest@localhost:5672/");

        if (declareDelayedRedelivery)
        {
            configurator.ConfigureTopology(t => t.DeclareDelayedRedelivery("orders", TimeSpan.FromMinutes(1)));
        }

        return configurator;
    }

    [Fact]
    public void Build_WhenReceiveEndpointNameEqualsLevelQueueName_Throws()
    {
        RabbitMqConfigurator configurator = CreateConfigurator();
        configurator.ReceiveEndpoint(LevelQueue, _ => { });

        Action act = () => configurator.Build();

        BareWireConfigurationException ex = act.Should().Throw<BareWireConfigurationException>().Which;
        ex.OptionName.Should().Be("ReceiveEndpoint");
        ex.OptionValue.Should().Be(LevelQueue);
        ex.ExpectedValue.Should().Be("a receive endpoint name that is not a delayed-redelivery level queue name");
    }

    [Fact]
    public void Build_WhenReceiveEndpointNameContainsInfix_Throws()
    {
        RabbitMqConfigurator configurator = CreateConfigurator(declareDelayedRedelivery: false);
        configurator.ReceiveEndpoint("x.delayed-redelivery.y", _ => { });

        Action act = () => configurator.Build();

        BareWireConfigurationException ex = act.Should().Throw<BareWireConfigurationException>().Which;
        ex.OptionName.Should().Be("ReceiveEndpoint");
        ex.OptionValue.Should().Be("x.delayed-redelivery.y");
        ex.ExpectedValue.Should().Be("a receive endpoint name that does not contain '.delayed-redelivery.'");
    }

    [Fact]
    public void Build_WhenLaterDeclareQueueUsesLevelQueueName_Throws()
    {
        RabbitMqConfigurator configurator = CreateConfigurator();
        configurator.ConfigureTopology(t => t.DeclareQueue(LevelQueue));

        Action act = () => configurator.Build();

        act.Should().Throw<BareWireConfigurationException>()
            .Which.OptionName.Should().Be("ConfigureTopology.DeclareQueue");
    }

    [Fact]
    public void Build_WhenConsumerDeclareTopologyQueueUsesLevelQueueName_Throws()
    {
        RabbitMqConfigurator configurator = CreateConfigurator();
        configurator.ReceiveEndpoint(
            "payments",
            e => e.Consumer<StubConsumer, StubMessage>(c => c.DeclareTopology("ex", LevelQueue, "#")));

        Action act = () => configurator.Build();

        // A consumer fragment adds the queue together with its binding, so the duplicate queue name fires first.
        act.Should().Throw<BareWireConfigurationException>()
            .Which.OptionName.Should().Be("ConfigureTopology.DeclareQueue");
    }

    [Fact]
    public void Build_WhenBindExchangeToQueueTargetsLevelQueue_Throws()
    {
        RabbitMqConfigurator configurator = CreateConfigurator();
        configurator.ConfigureTopology(t => t.BindExchangeToQueue("ex", LevelQueue, "#"));

        Action act = () => configurator.Build();

        BareWireConfigurationException ex = act.Should().Throw<BareWireConfigurationException>().Which;
        ex.OptionName.Should().Be("ConfigureTopology.BindExchangeToQueue");
        ex.OptionValue.Should().Be($"ex -> {LevelQueue}");
    }

    [Fact]
    public void Build_WhenBindRequestExchangeToQueueTargetsLevelQueue_Throws()
    {
        RabbitMqConfigurator configurator = CreateConfigurator();
        configurator.ConfigureTopology(t => t.BindRequestExchangeToQueue<OtherMessage>(LevelQueue));

        Action act = () => configurator.Build();

        act.Should().Throw<BareWireConfigurationException>()
            .Which.OptionName.Should().Be("ConfigureTopology.BindExchangeToQueue");
    }

    [Fact]
    public void Build_WhenAnotherQueueDeadLettersToLevelQueueThroughDefaultExchange_Throws()
    {
        RabbitMqConfigurator configurator = CreateConfigurator();
        configurator.ConfigureTopology(t => t.DeclareQueue(
            "payments",
            durable: true,
            autoDelete: false,
            arguments: new Dictionary<string, object>
            {
                ["x-dead-letter-exchange"] = string.Empty,
                ["x-dead-letter-routing-key"] = LevelQueue,
            }));

        Action act = () => configurator.Build();

        BareWireConfigurationException ex = act.Should().Throw<BareWireConfigurationException>().Which;
        ex.OptionName.Should().Be("ConfigureTopology.DeclareQueue.x-dead-letter-routing-key");
        ex.OptionValue.Should().Be("payments");
    }

    [Fact]
    public void Build_WhenQueueDeadLettersToNamedExchangeWithLevelQueueRoutingKey_DoesNotThrow()
    {
        RabbitMqConfigurator configurator = CreateConfigurator();
        configurator.ConfigureTopology(t => t.DeclareQueue(
            "payments",
            durable: true,
            autoDelete: false,
            arguments: new Dictionary<string, object>
            {
                ["x-dead-letter-exchange"] = "dlx",
                ["x-dead-letter-routing-key"] = LevelQueue,
            }));

        Action act = () => configurator.Build();

        act.Should().NotThrow();
    }

    [Fact]
    public void Build_WhenNamesDoNotCollide_SnapshotsDeclarations()
    {
        RabbitMqConfigurator configurator = CreateConfigurator();
        configurator.ReceiveEndpoint("orders", _ => { });

        RabbitMqTransportOptions options = configurator.Build();

        options.DelayedRedeliveryDeclarations.Should().ContainSingle()
            .Which.EndpointQueue.Should().Be("orders");
    }

    [Fact]
    public void Build_WhenNoDelayedRedeliveryDeclared_SnapshotIsEmpty()
    {
        RabbitMqConfigurator configurator = CreateConfigurator(declareDelayedRedelivery: false);

        RabbitMqTransportOptions options = configurator.Build();

        options.DelayedRedeliveryDeclarations.Should().BeEmpty();
    }

    [Fact]
    public void ValidateTopology_WhenTopologyIsNull_DoesNotThrow()
    {
        DelayedRedeliveryDeclaration declaration = DelayedRedeliveryTopology.CreateDeclaration(
            "orders", RabbitMqDelayedRedeliveryStrategy.TtlDeadLetterCascade, [TimeSpan.FromMinutes(1)], null, null);

        Action act = () => DelayedRedeliveryNameGuard.ValidateTopology(null, [declaration]);

        act.Should().NotThrow();
    }
}
