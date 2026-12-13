#pragma warning disable CA2012 // NSubstitute .Returns() on ValueTask is a known false positive
using System.Collections.Concurrent;
using AwesomeAssertions;
using BareWire.Abstractions;
using BareWire.Abstractions.Serialization;
using BareWire.Abstractions.Transport;
using BareWire.Bus;
using BareWire.FlowControl;
using BareWire.Pipeline;
using BareWire.Routing;
using BareWire.Serialization;
using BareWire.Transport.RabbitMQ;
using BareWire.UnitTests.Transport.InMemory;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using RabbitMQ.Client;
using RabbitMQ.Client.Exceptions;

namespace BareWire.UnitTests.Transport.RabbitMq;

/// <summary>
/// A broker nack on a real bus and a real adapter: the batch stops at the nacked message and resumes from it, at
/// most three times in total, so later messages never overtake it. A message the broker returns as unroutable is not.
/// </summary>
public sealed class RabbitMqPublishNackTests
{
    // Upper bound for an assertion that must not hang; never a fixed delay.
    private static readonly TimeSpan Guard = TimeSpan.FromSeconds(10);

    public sealed record MappedEvent(string Value);

    [Fact]
    public async Task PublishAsync_WhenTheBrokerNacksOnce_ResumesFromThatMessageAndKeepsTheOrder()
    {
        // Arrange — everything is queued before the publisher loop starts, so it goes out as one batch.
        await using Fixture fixture = new(Nack("2", times: 1));
        await fixture.PublishAsync("1", "2", "3");

        // Act
        fixture.Bus.StartPublishing();
        await fixture.WaitForAttemptsAsync(4);
        await fixture.Bus.DisposeAsync();

        // Assert
        fixture.Attempts.Should().Equal("1", "2", "2", "3");
        fixture.BusLog.Entries.Should().NotContain(e => e.Level == LogLevel.Error);
    }

    [Fact]
    public async Task PublishAsync_WhenTheBrokerAlwaysNacks_GivesUpAfterThreeAttemptsAndLogsTheType()
    {
        // Arrange
        await using Fixture fixture = new(Nack("1", times: int.MaxValue));
        await fixture.PublishAsync("1");

        // Act
        fixture.Bus.StartPublishing();
        await fixture.WaitForAttemptsAsync(3);
        await fixture.WaitForErrorAsync();
        await fixture.Bus.DisposeAsync();

        // Assert
        fixture.Attempts.Should().Equal("1", "1", "1");
        fixture.BusLog.Entries.Should().ContainSingle(e => e.Level == LogLevel.Error)
            .Which.Message.Should().Contain($"'{nameof(MappedEvent)}'");
    }

    [Fact]
    public async Task SendBatchUntilRefusedAsync_WhenTheBrokerNacks_ReportsTheRestAsRetryableWithoutSendingIt()
    {
        // Arrange
        await using Fixture fixture = new(Nack("2", times: 1));

        // Act
        IReadOnlyList<SendResult> results = await ((IOrderedRetryTransport)fixture.Adapter).SendBatchUntilRefusedAsync(
            [Outbound("1"), Outbound("2"), Outbound("3")], TestContext.Current.CancellationToken);

        // Assert
        results.Select(r => r.IsConfirmed).Should().Equal(true, false, false);
        results.Select(r => r.IsRetryable).Should().Equal(false, true, true);
        fixture.Attempts.Should().Equal("1", "2");
    }

    [Fact]
    public async Task SendBatchAsync_WhenTheBrokerNacks_StillSendsTheRestOfTheBatch()
    {
        // Arrange — the outbox dispatcher uses this method and orders its rows itself.
        await using Fixture fixture = new(Nack("2", times: 1));

        // Act
        IReadOnlyList<SendResult> results = await fixture.Adapter.SendBatchAsync(
            [Outbound("1"), Outbound("2"), Outbound("3")], TestContext.Current.CancellationToken);

        // Assert
        results.Select(r => r.IsConfirmed).Should().Equal(true, false, true);
        fixture.Attempts.Should().Equal("1", "2", "3");
    }

    [Fact]
    public async Task PublishAsync_WhenTheMessageIsReturnedAsUnroutable_IsNotPublishedAgain()
    {
        // Arrange — a missing binding is a topology error; another attempt cannot help.
        await using Fixture fixture = new((_, _) => new PublishException(1, isReturn: true));
        await fixture.PublishAsync("1");

        // Act
        fixture.Bus.StartPublishing();
        await fixture.WaitForErrorAsync();
        await fixture.Bus.DisposeAsync();

        // Assert
        fixture.Attempts.Should().Equal("1");
    }

    private static OutboundMessage Outbound(string id) => new(
        "key",
        new Dictionary<string, string> { ["BW-Exchange"] = "ex", ["message-id"] = MessageId(id) },
        new byte[] { 1 },
        "application/json");

    private static string MessageId(string id) => $"0000000{id}-0000-0000-0000-000000000000";

    private static Func<string, int, Exception?> Nack(string id, int times) =>
        (message, attempt) => message == id && attempt <= times ? new PublishException(1, isReturn: false) : null;

    // A real bus on the real adapter; only the broker connection is faked. MappedEvent is mapped to "ex".
    private sealed class Fixture : IAsyncDisposable
    {
        private readonly ConcurrentQueue<string> _attempts = new();

        public Fixture(Func<string, int, Exception?> fail)
        {
            IChannel channel = Substitute.For<IChannel>();
            channel.IsOpen.Returns(true);
            channel.BasicPublishAsync(
                    Arg.Any<string>(), Arg.Any<string>(), Arg.Any<bool>(), Arg.Any<BasicProperties>(),
                    Arg.Any<ReadOnlyMemory<byte>>(), Arg.Any<CancellationToken>())
                .Returns(call =>
                {
                    string id = call.ArgAt<BasicProperties>(3).MessageId![..8].TrimStart('0');
                    _attempts.Enqueue(id);
                    return fail(id, _attempts.Count(a => a == id)) is { } error
                        ? ValueTask.FromException(error)
                        : ValueTask.CompletedTask;
                });

            IConnection connection = Substitute.For<IConnection>();
            connection.IsOpen.Returns(true);
            connection.Endpoint.Returns(new AmqpTcpEndpoint("localhost", 5672));
            connection.CreateChannelAsync(Arg.Any<CreateChannelOptions?>(), Arg.Any<CancellationToken>())
                .Returns(Task.FromResult(channel));

            Adapter = new RabbitMqTransportAdapter(
                new RabbitMqTransportOptions
                {
                    ConnectionString = "amqp://guest:guest@rabbit.example:5672/",
                },
                AdapterLog)
            {
                CreateConnection = (_, _) => Task.FromResult(connection),
            };

            IMessageSerializer serializer = Substitute.For<IMessageSerializer>();
            serializer.ContentType.Returns("application/json");

            Bus = new BareWireBus(
                Adapter,
                new DefaultSerializerResolver(serializer),
                new MessagePipeline(
                    new MiddlewareChain([]),
                    Substitute.For<IDeserializerResolver>(),
                    NullLogger<MessagePipeline>.Instance,
                    new NullInstrumentation()),
                new FlowController(NullLogger<FlowController>.Instance),
                new PublishFlowControlOptions(),
                BusLog,
                new NullInstrumentation(),
                exchangeResolver: new ExchangeResolver(
                    new Dictionary<Type, string> { [typeof(MappedEvent)] = "ex" }),
                publisherRetryInitialDelay: TimeSpan.FromMilliseconds(1));
        }

        public BareWireBus Bus { get; }

        public RabbitMqTransportAdapter Adapter { get; }

        public CapturingLogger<BareWireBus> BusLog { get; } = new();

        public CapturingLogger<RabbitMqTransportAdapter> AdapterLog { get; } = new();

        public string[] Attempts => [.. _attempts];

        public async Task PublishAsync(params string[] ids)
        {
            foreach (string id in ids)
            {
                await Bus.PublishAsync(
                    new MappedEvent(id),
                    new Dictionary<string, string> { ["message-id"] = MessageId(id) },
                    TestContext.Current.CancellationToken);
            }
        }

        public Task WaitForAttemptsAsync(int count) => WaitUntilAsync(() => _attempts.Count >= count);

        public Task WaitForErrorAsync() =>
            WaitUntilAsync(() => BusLog.Entries.Any(e => e.Level == LogLevel.Error));

        private static async Task WaitUntilAsync(Func<bool> condition)
        {
            using CancellationTokenSource deadline = new(Guard);
            while (!condition())
                await Task.Delay(5, deadline.Token);
        }

        public async ValueTask DisposeAsync()
        {
            await Bus.DisposeAsync();
            await Adapter.DisposeAsync();
        }
    }
}
