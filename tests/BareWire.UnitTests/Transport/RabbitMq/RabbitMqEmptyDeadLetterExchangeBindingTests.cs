using AwesomeAssertions;
using BareWire.Abstractions;
using BareWire.Abstractions.Configuration;
using BareWire.Abstractions.Transport;
using BareWire.Transport.RabbitMQ;
using Microsoft.Extensions.DependencyInjection;

namespace BareWire.UnitTests.Transport.RabbitMq;

/// <summary>
/// An empty <c>x-dead-letter-exchange</c> is the broker's default exchange: it counts as a configured
/// dead-letter exchange only when a dead-letter routing key routes it to a queue other than the source queue.
/// </summary>
public sealed class RabbitMqEmptyDeadLetterExchangeBindingTests
{
    [Fact]
    public void HasDeadLetterExchange_EmptyNameWithRoutingKeyToOtherQueue_IsTrue()
    {
        var binding = new EndpointBinding
        {
            EndpointName = "orders",
            DeadLetterExchange = string.Empty,
            DeadLetterRoutingKey = "orders.parked",
        };

        binding.HasDeadLetterExchange.Should().BeTrue();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("orders")]
    public void HasDeadLetterExchange_EmptyNameRoutingBackToSourceQueue_IsFalse(string? routingKey)
    {
        // Without a routing key (or with the endpoint's own queue name) the default exchange would
        // dead-letter the message back into the source queue, which is not a dead-letter target.
        var binding = new EndpointBinding
        {
            EndpointName = "orders",
            DeadLetterExchange = string.Empty,
            DeadLetterRoutingKey = routingKey,
        };

        binding.HasDeadLetterExchange.Should().BeFalse();
    }

    [Fact]
    public void HasDeadLetterExchange_NullName_IsFalse()
    {
        var binding = new EndpointBinding { EndpointName = "orders", DeadLetterExchange = null };

        binding.HasDeadLetterExchange.Should().BeFalse();
    }

    [Fact]
    public void HasDeadLetterExchange_NamedExchange_IsTrue()
    {
        var binding = new EndpointBinding { EndpointName = "orders", DeadLetterExchange = "orders.dlx" };

        binding.HasDeadLetterExchange.Should().BeTrue();
    }

    [Fact]
    public void AddBareWireRabbitMq_QueueWithEmptyDlxAndRoutingKey_SetsHasDeadLetterExchange()
    {
        var services = new ServiceCollection();
        services.AddLogging();

        services.AddBareWireRabbitMq(rmq =>
        {
            rmq.Host("amqp://guest:guest@localhost:5672/");
            rmq.ConfigureTopology(t =>
            {
                t.DeclareQueue("orders.parked", durable: true);
                t.DeclareQueue("orders", durable: true, arguments: new Dictionary<string, object>
                {
                    ["x-dead-letter-exchange"] = string.Empty,
                    ["x-dead-letter-routing-key"] = "orders.parked",
                });
            });
            rmq.ReceiveEndpoint("orders", e => e.Consumer<DummyConsumer, DummyMessage>());
        });

        using var provider = services.BuildServiceProvider();
        var bindings = provider.GetRequiredService<IReadOnlyList<EndpointBinding>>();
        EndpointBinding binding = bindings.Should().ContainSingle().Which;
        binding.HasDeadLetterExchange.Should().BeTrue();
        binding.DeadLetterExchange.Should().BeEmpty();
        binding.DeadLetterRoutingKey.Should().Be("orders.parked");
    }

    private sealed record DummyMessage(string Id);

    private sealed class DummyConsumer : IConsumer<DummyMessage>
    {
        public Task ConsumeAsync(ConsumeContext<DummyMessage> context) => Task.CompletedTask;
    }
}
