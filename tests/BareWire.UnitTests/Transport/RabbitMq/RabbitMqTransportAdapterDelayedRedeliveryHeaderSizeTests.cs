#pragma warning disable CA2012 // NSubstitute .Returns()/Received on ValueTask is a known false positive
using System.Buffers;
using System.Reflection;
using AwesomeAssertions;
using BareWire.Abstractions.Exceptions;
using BareWire.Abstractions.Transport;
using BareWire.Transport.RabbitMQ;
using BareWire.Transport.RabbitMQ.Internal;
using BareWire.UnitTests.Transport.InMemory;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using RabbitMQ.Client;
using Xunit;

namespace BareWire.UnitTests.Transport.RabbitMq;

/// <summary>
/// Guards the size check of a delayed copy: the headers of the copy must fit one AMQP content header frame, or the
/// original is dead-lettered with <c>headers_too_large</c> before any channel is touched.
/// </summary>
public sealed class RabbitMqTransportAdapterDelayedRedeliveryHeaderSizeTests
{
    private const string Endpoint = "orders";
    private static readonly TimeSpan Delay = TimeSpan.FromSeconds(30);

    private static readonly FieldInfo PublishConnectionField = typeof(RabbitMqTransportAdapter)
        .GetField("_publishConnection", BindingFlags.NonPublic | BindingFlags.Instance)!;

    // A decoded invalid UTF-8 byte is U+FFFD, which takes three bytes in the copy.
    private static string ReplacementChars(int count) => new('�', count);

    public static TheoryData<int, bool> DefaultFrameMaxCases() => new()
    {
        { 50_000, true },   // 150 000 bytes after UTF-8 encoding: above 128 KiB
        { 43_000, false },  // 129 000 bytes: below it
    };

    [Theory]
    [MemberData(nameof(DefaultFrameMaxCases))]
    public async Task RedeliverAsync_ReplacementCharHeader_NoOpenConnection_UsesBrokerDefaultFrameMax(
        int replacementChars, bool rejected)
    {
        await using Rig rig = CreateRig(out IChannel channel);
        using InboundMessage message = CreateMessage(ReplacementChars(replacementChars));

        Func<Task> act = async () => await rig.Adapter.RedeliverAsync(message, 1, Delay);

        if (rejected)
        {
            (await act.Should().ThrowAsync<DelayedRedeliveryRejectedException>())
                .Which.Reason.Should().Be("headers_too_large");
            rig.FactoryCalls.Should().Be(0);
            await AssertNotPublishedAsync(channel);
        }
        else
        {
            await act.Should().NotThrowAsync();
            rig.FactoryCalls.Should().Be(1);
        }
    }

    [Fact]
    public async Task RedeliverAsync_HeadersExactlyFitNegotiatedFrameMax_IsPublished()
    {
        await using Rig rig = CreateRig(out _);
        using InboundMessage message = CreateMessage(ReplacementChars(2_000));
        uint estimate = EstimateFor(rig, message);
        using ConnectionScope scope = UseConnection(rig, frameMax: estimate);
        _ = scope;

        Func<Task> act = async () => await rig.Adapter.RedeliverAsync(message, 1, Delay);

        await act.Should().NotThrowAsync();
        rig.FactoryCalls.Should().Be(1);
    }

    [Fact]
    public async Task RedeliverAsync_HeadersOneByteOverNegotiatedFrameMax_ThrowsRejectedWithoutChannelOrPublish()
    {
        await using Rig rig = CreateRig(out IChannel channel);
        using InboundMessage message = CreateMessage(ReplacementChars(2_000));
        uint estimate = EstimateFor(rig, message);
        using ConnectionScope scope = UseConnection(rig, frameMax: estimate - 1);
        _ = scope;

        Func<Task> act = async () => await rig.Adapter.RedeliverAsync(message, 1, Delay);

        (await act.Should().ThrowAsync<DelayedRedeliveryRejectedException>())
            .Which.Reason.Should().Be("headers_too_large");
        rig.FactoryCalls.Should().Be(0);
        await AssertNotPublishedAsync(channel);
    }

    [Fact]
    public async Task RedeliverAsync_NegotiatedFrameMaxIsUnlimited_PublishesLargeHeaders()
    {
        await using Rig rig = CreateRig(out _);
        using InboundMessage message = CreateMessage(ReplacementChars(60_000));
        using ConnectionScope scope = UseConnection(rig, frameMax: 0);
        _ = scope;

        Func<Task> act = async () => await rig.Adapter.RedeliverAsync(message, 1, Delay);

        await act.Should().NotThrowAsync();
        rig.FactoryCalls.Should().Be(1);
    }

    [Fact]
    public async Task RedeliverAsync_ClosedConnection_FallsBackToBrokerDefaultFrameMax()
    {
        await using Rig rig = CreateRig(out _);
        using InboundMessage message = CreateMessage(ReplacementChars(50_000));
        using ConnectionScope scope = UseConnection(rig, frameMax: 0, open: false);
        _ = scope;

        Func<Task> act = async () => await rig.Adapter.RedeliverAsync(message, 1, Delay);

        (await act.Should().ThrowAsync<DelayedRedeliveryRejectedException>())
            .Which.Reason.Should().Be("headers_too_large");
    }

    // ── Harness ───────────────────────────────────────────────────────────────

    private sealed class Rig : IAsyncDisposable
    {
        private int _factoryCalls;

        internal Rig(IChannel channel)
        {
            Adapter = new RabbitMqTransportAdapter(
                new RabbitMqTransportOptions
                {
                    ConnectionString = "amqp://guest:guest@rabbit.example:5672/",
                    DelayedRedeliveryConfirmTimeout = TimeSpan.FromSeconds(5),
                },
                new CapturingLogger<RabbitMqTransportAdapter>(),
                headerMapper: null,
                timeProvider: new FakeTimeProvider());
            Adapter.CreateConnection = (_, _) => Task.FromException<IConnection>(
                new InvalidOperationException("CreateConnection seam not configured by this test."));
            Adapter.CreateDelayedRedeliveryChannel = _ =>
            {
                Interlocked.Increment(ref _factoryCalls);
                return Task.FromResult(channel);
            };

            var consumer = new RabbitMqConsumer(
                Substitute.For<IChannel>(),
                System.Threading.Channels.Channel.CreateBounded<InboundMessage>(1),
                new RabbitMqHeaderMapper(),
                "c1")
            {
                EndpointName = Endpoint,
            };
            ((System.Collections.Concurrent.ConcurrentDictionary<string, RabbitMqConsumer>)typeof(RabbitMqTransportAdapter)
                .GetField("_activeConsumers", BindingFlags.NonPublic | BindingFlags.Instance)!
                .GetValue(Adapter)!)["c1"] = consumer;
        }

        internal RabbitMqTransportAdapter Adapter { get; }

        internal int FactoryCalls => Volatile.Read(ref _factoryCalls);

        public ValueTask DisposeAsync() => Adapter.DisposeAsync();
    }

    // Puts a substitute connection in the adapter's publish slot and takes it out again before the adapter is
    // disposed, so the dispose does not try to close a substitute.
    private sealed class ConnectionScope(Rig rig) : IDisposable
    {
        public void Dispose() => PublishConnectionField.SetValue(rig.Adapter, null);
    }

    private static ConnectionScope UseConnection(Rig rig, uint frameMax, bool open = true)
    {
        IConnection connection = Substitute.For<IConnection>();
        connection.IsOpen.Returns(open);
        connection.FrameMax.Returns(frameMax);
        PublishConnectionField.SetValue(rig.Adapter, connection);
        return new ConnectionScope(rig);
    }

    private static Rig CreateRig(out IChannel channel)
    {
        channel = Substitute.For<IChannel>();
        channel.IsOpen.Returns(true);
        channel.CloseAsync(Arg.Any<ushort>(), Arg.Any<string>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(Task.CompletedTask);
        channel.DisposeAsync().Returns(_ => ValueTask.CompletedTask);
        channel.BasicPublishAsync(
                Arg.Any<string>(), Arg.Any<string>(), Arg.Any<bool>(), Arg.Any<BasicProperties>(),
                Arg.Any<ReadOnlyMemory<byte>>(), Arg.Any<CancellationToken>())
            .Returns(ValueTask.CompletedTask);
        return new Rig(channel);
    }

    private static InboundMessage CreateMessage(string headerValue)
    {
        var headers = new Dictionary<string, string>
        {
            ["BW-ConsumerChannelId"] = "c1",
            ["message-id"] = "7a1f5a0e-1d2b-4c1a-9b53-0d3b9a1d6c11",
            ["x-custom"] = headerValue,
        };

        return new InboundMessage(
            "7a1f5a0e-1d2b-4c1a-9b53-0d3b9a1d6c11", headers, new ReadOnlySequence<byte>(new byte[] { 1, 2, 3 }), 7);
    }

    // The size the adapter computes for the copy of the message at level 1, built the way RedeliverAsync builds it.
    private static uint EstimateFor(Rig rig, InboundMessage message)
    {
        _ = rig;
        (Dictionary<string, string> copyHeaders, int deferrals) =
            DelayedRedeliveryCopyHeaders.Build(message.Headers, 1);
        (BasicProperties props, Dictionary<string, object?> amqpHeaders) =
            new RabbitMqHeaderMapper().MapOutboundForDelayedRedelivery(copyHeaders, 1, deferrals);
        props.Headers = amqpHeaders;
        return checked((uint)DelayedRedeliveryHeaderSize.Estimate(props, amqpHeaders));
    }

    private static async Task AssertNotPublishedAsync(IChannel channel) =>
        await channel.DidNotReceive().BasicPublishAsync(
            Arg.Any<string>(), Arg.Any<string>(), Arg.Any<bool>(), Arg.Any<BasicProperties>(),
            Arg.Any<ReadOnlyMemory<byte>>(), Arg.Any<CancellationToken>());
}
