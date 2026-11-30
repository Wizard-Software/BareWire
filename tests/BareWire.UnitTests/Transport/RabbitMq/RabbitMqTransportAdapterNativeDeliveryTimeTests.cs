#pragma warning disable CA2012 // NSubstitute .Returns() on ValueTask is a known false positive
using System.Buffers;
using System.Collections.Concurrent;
using System.Reflection;
using System.Threading.Channels;
using AwesomeAssertions;
using BareWire.Abstractions;
using BareWire.Abstractions.Exceptions;
using BareWire.Abstractions.Transport;
using BareWire.Transport.RabbitMQ;
using BareWire.Transport.RabbitMQ.Internal;
using BareWire.Transport.RabbitMQ.Topology;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using RabbitMQ.Client;
using RabbitMQ.Client.Exceptions;
using Xunit;

namespace BareWire.UnitTests.Transport.RabbitMq;

/// <summary>
/// Guards the native branch of <c>IDelayedRedeliveryTransport.RedeliverAsync</c> of the RabbitMQ adapter: the copy goes
/// to the endpoint queue itself with an <c>x-opt-delivery-time</c> header, without a level queue.
/// </summary>
public sealed class RabbitMqTransportAdapterNativeDeliveryTimeTests
{
    private const string Endpoint = "orders";
    private const string ChannelIdHeader = "BW-ConsumerChannelId";
    private const string DeliveryTimeHeader = "x-opt-delivery-time";
    private static readonly TimeSpan Delay = TimeSpan.FromSeconds(30);

    // ── Harness ───────────────────────────────────────────────────────────────

    private sealed record PublishedMessage(
        string Exchange, string RoutingKey, bool Mandatory, BasicProperties Properties);

    private static DelayedRedeliveryDeclaration Native(string endpointQueue) =>
#pragma warning disable BWEXP0043 // the test exercises the experimental strategy
        new(
            endpointQueue,
            RabbitMqDelayedRedeliveryStrategy.NativeDeliveryTime,
            [TimeSpan.FromSeconds(30)],
            [],
            null,
            null);
#pragma warning restore BWEXP0043

    private sealed class Rig : IAsyncDisposable
    {
        internal Rig(
            IChannel channel,
            IReadOnlyList<DelayedRedeliveryDeclaration> declarations,
            RabbitMqHeaderMapper? headerMapper = null,
            string? consumerEndpoint = Endpoint)
        {
            Time = new FakeTimeProvider(new DateTimeOffset(2026, 11, 29, 12, 0, 0, TimeSpan.Zero));
            Options = new RabbitMqTransportOptions
            {
                ConnectionString = "amqp://guest:guest@rabbit.example:5672/",
                DelayedRedeliveryConfirmTimeout = TimeSpan.FromSeconds(5),
                DelayedRedeliveryDeclarations = declarations,
            };
            Adapter = new RabbitMqTransportAdapter(
                Options,
                NullLogger<RabbitMqTransportAdapter>.Instance,
                headerMapper ?? new RabbitMqHeaderMapper(),
                Time);
            Adapter.CreateConnection = (_, _) => Task.FromException<IConnection>(
                new InvalidOperationException("CreateConnection seam not configured by this test."));
            Adapter.CreateDelayedRedeliveryChannel = _ => Task.FromResult(channel);

            if (consumerEndpoint is not null)
            {
                RegisterConsumer(consumerEndpoint);
            }
        }

        internal RabbitMqTransportAdapter Adapter { get; }

        internal RabbitMqTransportOptions Options { get; }

        internal FakeTimeProvider Time { get; }

        internal void RegisterConsumer(string endpointName, string channelId = "c1")
        {
            var consumer = new RabbitMqConsumer(
                Substitute.For<IChannel>(),
                Channel.CreateBounded<InboundMessage>(1),
                new RabbitMqHeaderMapper(),
                channelId)
            {
                EndpointName = endpointName,
            };
            ((ConcurrentDictionary<string, RabbitMqConsumer>)typeof(RabbitMqTransportAdapter)
                .GetField("_activeConsumers", BindingFlags.NonPublic | BindingFlags.Instance)!
                .GetValue(Adapter)!)[channelId] = consumer;
        }

        public ValueTask DisposeAsync() => Adapter.DisposeAsync();
    }

    // A channel whose publish is recorded and confirmed at once.
    private static IChannel CreateChannel(List<PublishedMessage> recorded)
    {
        IChannel channel = Substitute.For<IChannel>();
        channel.IsOpen.Returns(true);
        channel.CloseAsync(Arg.Any<ushort>(), Arg.Any<string>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(Task.CompletedTask);
        channel.DisposeAsync().Returns(_ => ValueTask.CompletedTask);
        channel.BasicPublishAsync(
                Arg.Any<string>(), Arg.Any<string>(), Arg.Any<bool>(), Arg.Any<BasicProperties>(),
                Arg.Any<ReadOnlyMemory<byte>>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                lock (recorded)
                {
                    recorded.Add(new PublishedMessage(
                        call.ArgAt<string>(0),
                        call.ArgAt<string>(1),
                        call.ArgAt<bool>(2),
                        call.ArgAt<BasicProperties>(3)));
                }

                return ValueTask.CompletedTask;
            });
        return channel;
    }

    private static IChannel CreateFailingChannel(Exception failure)
    {
        IChannel channel = CreateChannel([]);
        channel.BasicPublishAsync(
                Arg.Any<string>(), Arg.Any<string>(), Arg.Any<bool>(), Arg.Any<BasicProperties>(),
                Arg.Any<ReadOnlyMemory<byte>>(), Arg.Any<CancellationToken>())
            .Returns(_ => ValueTask.FromException(failure));
        return channel;
    }

    private static InboundMessage CreateMessage(Dictionary<string, string>? extra = null)
    {
        const string messageId = "7a1f5a0e-1d2b-4c1a-9b53-0d3b9a1d6c11";
        var headers = new Dictionary<string, string>
        {
            [ChannelIdHeader] = "c1",
            ["message-id"] = messageId,
        };
        if (extra is not null)
        {
            foreach (KeyValuePair<string, string> pair in extra)
            {
                headers[pair.Key] = pair.Value;
            }
        }

        return new InboundMessage(messageId, headers, new ReadOnlySequence<byte>(new byte[] { 1, 2, 3 }), 7);
    }

    // ── Native branch ─────────────────────────────────────────────────────────

    [Fact]
    public async Task RedeliverAsync_Native_PublishesToEndpointQueueWithDeliveryTimeHeader()
    {
        var recorded = new List<PublishedMessage>();
        await using var rig = new Rig(CreateChannel(recorded), [Native(Endpoint)]);
        using InboundMessage message = CreateMessage();

        await rig.Adapter.RedeliverAsync(message, 1, Delay);

        PublishedMessage published = recorded.Should().ContainSingle().Subject;
        published.Exchange.Should().BeEmpty();
        published.RoutingKey.Should().Be(Endpoint);
        published.Mandatory.Should().BeTrue();
        published.Properties.Persistent.Should().BeTrue();
        IDictionary<string, object?> headers = published.Properties.Headers!;
        headers[DeliveryTimeHeader].Should().BeOfType<long>()
            .Which.Should().Be(rig.Time.GetUtcNow().ToUnixTimeMilliseconds() + 30_000);
        headers["BW-DelayedRedeliveryCount"].Should().Be("1");
    }

    [Fact]
    public async Task RedeliverAsync_Native_IncomingDeliveryTimeHeader_IsReplacedNotCopied()
    {
        var recorded = new List<PublishedMessage>();
        await using var rig = new Rig(CreateChannel(recorded), [Native(Endpoint)]);
        using InboundMessage message = CreateMessage(new Dictionary<string, string> { [DeliveryTimeHeader] = "123" });

        await rig.Adapter.RedeliverAsync(message, 1, Delay);

        recorded.Single().Properties.Headers![DeliveryTimeHeader].Should().BeOfType<long>()
            .Which.Should().Be(rig.Time.GetUtcNow().ToUnixTimeMilliseconds() + 30_000);
    }

    [Fact]
    public async Task RedeliverAsync_Native_MappedHeaderTargetingDeliveryTime_IsOverwrittenWithComputedValue()
    {
        // The mapping guard forbids this mapping publicly, so the test bypasses it.
        var config = new RabbitMqHeaderMappingConfigurator();
        ((Dictionary<string, string>)config.CustomMappings)["X-Due"] = DeliveryTimeHeader;
        var recorded = new List<PublishedMessage>();
        await using var rig = new Rig(
            CreateChannel(recorded), [Native(Endpoint)], headerMapper: new RabbitMqHeaderMapper(config));
        using InboundMessage message = CreateMessage(new Dictionary<string, string> { ["X-Due"] = "123" });

        await rig.Adapter.RedeliverAsync(message, 1, Delay);

        // An indexer assignment after the mapping wins; a TryAdd would keep the mapped "123".
        recorded.Single().Properties.Headers![DeliveryTimeHeader].Should().BeOfType<long>()
            .Which.Should().Be(rig.Time.GetUtcNow().ToUnixTimeMilliseconds() + 30_000);
    }

    [Fact]
    public async Task RedeliverAsync_Native_SubSecondDelay_IsPublished()
    {
        var recorded = new List<PublishedMessage>();
        await using var rig = new Rig(CreateChannel(recorded), [Native(Endpoint)]);
        using InboundMessage message = CreateMessage();

        await rig.Adapter.RedeliverAsync(message, 1, TimeSpan.FromMilliseconds(1500));

        recorded.Single().Properties.Headers![DeliveryTimeHeader].Should().BeOfType<long>()
            .Which.Should().Be(rig.Time.GetUtcNow().ToUnixTimeMilliseconds() + 1500);
    }

    [Fact]
    public async Task RedeliverAsync_Native_EndpointWhoseLevelNameWouldExceed255Bytes_IsPublished()
    {
        string longName = new('q', 240);
        var recorded = new List<PublishedMessage>();
        await using var rig = new Rig(CreateChannel(recorded), [Native(longName)], consumerEndpoint: longName);
        using InboundMessage message = CreateMessage();

        await rig.Adapter.RedeliverAsync(message, 1, Delay);

        recorded.Should().ContainSingle().Which.RoutingKey.Should().Be(longName);
    }

    [Fact]
    public async Task RedeliverAsync_Native_WhenBrokerNacks_ThrowsRejectedWithConfirmNackReason()
    {
        await using var rig = new Rig(
            CreateFailingChannel(new PublishException(1UL, isReturn: false)), [Native(Endpoint)]);
        using InboundMessage message = CreateMessage();

        Func<Task> act = async () => await rig.Adapter.RedeliverAsync(message, 2, Delay);

        DelayedRedeliveryRejectedException ex =
            (await act.Should().ThrowAsync<DelayedRedeliveryRejectedException>()).Which;
        ex.Reason.Should().Be("confirm_nack");
        ex.EndpointName.Should().Be(Endpoint);
        ex.Level.Should().Be(2);
    }

    [Fact]
    public async Task RedeliverAsync_Native_WhenReturned_ThrowsRejectedWithReturnedReason()
    {
        await using var rig = new Rig(
            CreateFailingChannel(new PublishException(1UL, isReturn: true)), [Native(Endpoint)]);
        using InboundMessage message = CreateMessage();

        Func<Task> act = async () => await rig.Adapter.RedeliverAsync(message, 1, Delay);

        (await act.Should().ThrowAsync<DelayedRedeliveryRejectedException>()).Which.Reason.Should().Be("returned");
    }

    [Fact]
    public async Task RedeliverAsync_CascadeDeclarationForOtherEndpoint_KeepsLevelQueueRouting()
    {
        var recorded = new List<PublishedMessage>();
        await using var rig = new Rig(CreateChannel(recorded), [Native("payments")]);
        using InboundMessage message = CreateMessage();

        await rig.Adapter.RedeliverAsync(message, 1, Delay);

        recorded.Should().ContainSingle().Which.RoutingKey.Should().Be("orders.delayed-redelivery.30s");
        recorded.Single().Properties.Headers!.Keys.Should().NotContain(DeliveryTimeHeader);
    }
}
