using AwesomeAssertions;
using BareWire.Transport.Kafka;
using BareWire.Transport.Kafka.Configuration;
using BareWire.Transport.RabbitMQ;
using Confluent.Kafka;
using Microsoft.Extensions.Logging.Abstractions;
using RabbitMQ.Client;
using Xunit;

namespace BareWire.IntegrationTests.Transport;

/// <summary>
/// Proves on real RabbitMQ and Kafka brokers that a message whose handler ends long after the bus began to stop is
/// still settled, so the broker does not deliver it again.
/// </summary>
[Trait("Category", "Integration")]
public sealed class LateHandlerShutdownTests(AspireFixture fixture) : IClassFixture<AspireFixture>
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StopAsync_RabbitMqHandlerEndsLongAfterStop_MessageIsAcked(bool ordered)
    {
        // Arrange
        using CancellationTokenSource cts = new(TimeSpan.FromSeconds(120));
        string queue = $"test-late-{Guid.NewGuid():N}";
        string connectionString = fixture.GetRabbitMqConnectionString();
        await using RabbitMqTransportAdapter producer = new(
            new RabbitMqTransportOptions { ConnectionString = connectionString },
            NullLogger<RabbitMqTransportAdapter>.Instance);
        var topology = new RabbitMqTopologyConfigurator();
        topology.DeclareQueue(queue, durable: true, autoDelete: false);
        await producer.DeployTopologyAsync(topology.Build(), cts.Token);
        await producer.SendBatchAsync([LateHandlerShutdownScenario.NewMessage(queue)], cts.Token);

        // Act
        int invocations = await LateHandlerShutdownScenario.RunAsync(
            services => services.AddBareWireRabbitMq(rmq =>
            {
                rmq.Host(connectionString);
                rmq.ReceiveEndpoint(queue, e => LateHandlerShutdownScenario.ConfigureEndpoint(e, ordered));
            }),
            cts.Token);

        // Assert — the bus has closed its connection, so an unsettled message would be back in the queue.
        var factory = new ConnectionFactory { Uri = new Uri(connectionString) };
        await using IConnection connection = await factory.CreateConnectionAsync(cts.Token);
        await using IChannel channel = await connection.CreateChannelAsync(cancellationToken: cts.Token);
        uint left = await channel.QueueDeleteAsync(queue, false, false, cancellationToken: cts.Token);
        invocations.Should().Be(1);
        left.Should().Be(0, "the handler finished its work, so the message must be acknowledged");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StopAsync_KafkaHandlerEndsLongAfterStop_OffsetIsCommitted(bool ordered)
    {
        // Arrange
        using CancellationTokenSource cts = new(TimeSpan.FromSeconds(120));
        string topic = $"test-late-{Guid.NewGuid():N}";
        string group = $"grp-{topic}";
        string bootstrap = fixture.GetKafkaBootstrapServers();
        await using KafkaTransportAdapter producer = new(
            new KafkaTransportOptions { BootstrapServers = bootstrap, GroupId = $"producer-{topic}" },
            NullLogger<KafkaTransportAdapter>.Instance);
        var topology = new KafkaTopologyConfigurator();
        topology.DeclareQueue(topic, durable: true, autoDelete: false);
        await producer.DeployTopologyAsync(topology.Build(), cts.Token);
        await producer.SendBatchAsync([LateHandlerShutdownScenario.NewMessage(topic)], cts.Token);

        // Act
        int invocations = await LateHandlerShutdownScenario.RunAsync(
            services => services.AddBareWireKafka(k =>
            {
                k.BootstrapServers(bootstrap);
                k.ConsumerGroup(group);
                k.ReceiveEndpoint(topic, e => LateHandlerShutdownScenario.ConfigureEndpoint(e, ordered));
            }),
            cts.Token);

        // Assert
        using IConsumer<byte[], byte[]> reader = new ConsumerBuilder<byte[], byte[]>(
            new ConsumerConfig { BootstrapServers = bootstrap, GroupId = group }).Build();
        List<TopicPartitionOffset> committed = reader.Committed(
            [new TopicPartition(topic, 0)], TimeSpan.FromSeconds(15));
        invocations.Should().Be(1);
        committed.Should().ContainSingle().Which.Offset.Value.Should().Be(
            1, "the handler finished its work, so the group must not read the message again");
    }
}
