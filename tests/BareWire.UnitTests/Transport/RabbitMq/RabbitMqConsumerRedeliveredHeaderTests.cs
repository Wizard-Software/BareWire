using System.Threading.Channels;
using AwesomeAssertions;
using BareWire.Abstractions.Transport;
using BareWire.Transport.RabbitMQ;
using BareWire.Transport.RabbitMQ.Internal;
using NSubstitute;
using RabbitMQ.Client;

namespace BareWire.UnitTests.Transport.RabbitMq;

/// <summary>
/// Guards how the consumer exposes the broker's <c>redelivered</c> flag: as the internal <c>BW-Redelivered</c>
/// header stamped after the header mapper, never taken from the wire.
/// </summary>
public sealed class RabbitMqConsumerRedeliveredHeaderTests
{
    private const string RedeliveredHeader = "BW-Redelivered";

    // ── Helpers ───────────────────────────────────────────────────────────────

    private static RabbitMqConsumer CreateConsumer(Channel<InboundMessage> inbound)
    {
        IChannel channel = Substitute.For<IChannel>();
        channel.IsOpen.Returns(true);
        return new RabbitMqConsumer(channel, inbound, new RabbitMqHeaderMapper(), "c1")
        {
            AssignedTag = "ctag",
            EndpointName = "orders",
        };
    }

    private static IReadOnlyBasicProperties CreatePropertiesWithHeaders(IDictionary<string, object?> headers)
    {
        var props = Substitute.For<IReadOnlyBasicProperties>();
        props.MessageId.Returns(string.Empty);
        props.CorrelationId.Returns(string.Empty);
        props.ContentType.Returns(string.Empty);
        props.Type.Returns(string.Empty);
        props.Headers.Returns(headers);
        return props;
    }

    private static async Task<IReadOnlyDictionary<string, string>> DeliverAsync(
        bool redelivered,
        IReadOnlyBasicProperties? properties = null)
    {
        var inbound = Channel.CreateBounded<InboundMessage>(8);
        RabbitMqConsumer consumer = CreateConsumer(inbound);

        await consumer.HandleBasicDeliverAsync(
            "ctag",
            1,
            redelivered,
            string.Empty,
            "rk",
            properties ?? Substitute.For<IReadOnlyBasicProperties>(),
            new byte[] { 1 },
            TestContext.Current.CancellationToken);

        inbound.Reader.TryRead(out InboundMessage? message).Should().BeTrue();
        using (message)
        {
            return new Dictionary<string, string>(message!.Headers, StringComparer.Ordinal);
        }
    }

    // ── Tests ─────────────────────────────────────────────────────────────────

    [Fact]
    public async Task HandleBasicDeliverAsync_Redelivered_StampsRedeliveredHeader()
    {
        IReadOnlyDictionary<string, string> headers = await DeliverAsync(redelivered: true);

        headers.Should().ContainKey(RedeliveredHeader).WhoseValue.Should().Be("true");
    }

    [Fact]
    public async Task HandleBasicDeliverAsync_FirstDelivery_HasNoRedeliveredHeader()
    {
        IReadOnlyDictionary<string, string> headers = await DeliverAsync(redelivered: false);

        headers.Should().NotContainKey(RedeliveredHeader);
    }

    [Fact]
    public async Task HandleBasicDeliverAsync_FirstDeliveryWithWireRedeliveredHeader_HasNoRedeliveredHeader()
    {
        IReadOnlyBasicProperties props = CreatePropertiesWithHeaders(
            new Dictionary<string, object?> { [RedeliveredHeader] = "true" });

        IReadOnlyDictionary<string, string> headers = await DeliverAsync(redelivered: false, props);

        headers.Should().NotContainKey(RedeliveredHeader);
    }

    [Fact]
    public async Task HandleBasicDeliverAsync_FirstDeliveryWithLowercaseWireRedeliveredHeader_HasNoRedeliveredHeader()
    {
        IReadOnlyBasicProperties props = CreatePropertiesWithHeaders(
            new Dictionary<string, object?> { ["bw-redelivered"] = "true" });

        IReadOnlyDictionary<string, string> headers = await DeliverAsync(redelivered: false, props);

        headers.Keys.Should().NotContain(k => string.Equals(k, RedeliveredHeader, StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task HandleBasicDeliverAsync_RedeliveredWithForgedWireHeader_StampOverridesWire()
    {
        IReadOnlyBasicProperties props = CreatePropertiesWithHeaders(
            new Dictionary<string, object?> { [RedeliveredHeader] = "false" });

        IReadOnlyDictionary<string, string> headers = await DeliverAsync(redelivered: true, props);

        headers.Should().ContainKey(RedeliveredHeader).WhoseValue.Should().Be("true");
        headers.Keys.Count(k => string.Equals(k, RedeliveredHeader, StringComparison.OrdinalIgnoreCase))
            .Should().Be(1);
    }
}
