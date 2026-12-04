#pragma warning disable CA2012 // NSubstitute .Returns()/Received on ValueTask is a known false positive
using System.Buffers;
using System.Collections.Concurrent;
using System.Reflection;
using AwesomeAssertions;
using BareWire.Abstractions;
using BareWire.Abstractions.Transport;
using BareWire.Transport.RabbitMQ;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using RabbitMQ.Client;

namespace BareWire.UnitTests.Transport.RabbitMq;

/// <summary>
/// Characterizes <see cref="RabbitMqTransportAdapter.SettleAsync"/>: the exact channel call (and arguments) each
/// <see cref="SettlementAction"/> maps to, the <c>Defer</c> gate, the guards (null message, disposed adapter,
/// unknown action) and the cancellation-token pass-through. Resolution of the channel by header is covered by
/// <c>RabbitMqTransportAdapterChannelResolutionTests</c>.
/// </summary>
public sealed class RabbitMqTransportAdapterSettlementTests
{
    private const string ChannelIdHeader = "BW-ConsumerChannelId";
    private const string ChannelId = "ch-settle";
    private const ulong DeliveryTag = 42UL;

    private static RabbitMqTransportAdapter CreateAdapter(bool deferEnabled = false) =>
        new(
            new RabbitMqTransportOptions
            {
                ConnectionString = "amqp://guest:guest@localhost:5672/",
                DeferEnabled = deferEnabled,
            },
            NullLogger<RabbitMqTransportAdapter>.Instance);

    // Stubs the settlement methods plus IsOpen / CloseAsync / DisposeAsync so that adapter disposal is deterministic.
    private static IChannel CreateOpenChannel()
    {
        IChannel channel = Substitute.For<IChannel>();
        channel.IsOpen.Returns(true);
        channel.CloseAsync(Arg.Any<CancellationToken>()).Returns(Task.CompletedTask);
        channel.DisposeAsync().Returns(_ => ValueTask.CompletedTask);
        channel.BasicAckAsync(Arg.Any<ulong>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(_ => ValueTask.CompletedTask);
        channel.BasicNackAsync(Arg.Any<ulong>(), Arg.Any<bool>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(_ => ValueTask.CompletedTask);
        channel.BasicRejectAsync(Arg.Any<ulong>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(_ => ValueTask.CompletedTask);
        return channel;
    }

    private static IChannel RegisterChannel(RabbitMqTransportAdapter adapter)
    {
        FieldInfo? field = typeof(RabbitMqTransportAdapter)
            .GetField("_activeConsumerChannels", BindingFlags.NonPublic | BindingFlags.Instance);

        field.Should().NotBeNull("_activeConsumerChannels field must exist on RabbitMqTransportAdapter");

        var channels = (ConcurrentDictionary<string, IChannel>)field!.GetValue(adapter)!;
        IChannel channel = CreateOpenChannel();
        channels[ChannelId] = channel;
        return channel;
    }

    private static InboundMessage CreateMessage() =>
        new(
            "m-1",
            new Dictionary<string, string> { [ChannelIdHeader] = ChannelId },
            ReadOnlySequence<byte>.Empty,
            deliveryTag: DeliveryTag);

    private static IEnumerable<NSubstitute.Core.ICall> SettlementCalls(IChannel channel) =>
        channel.ReceivedCalls()
            .Where(c => c.GetMethodInfo().Name is "BasicAckAsync" or "BasicNackAsync" or "BasicRejectAsync");

    private static void AssertNoSettlement(IChannel channel) => SettlementCalls(channel).Should().BeEmpty();

    private static async Task AssertNoNackAsync(IChannel channel, bool requeue) =>
        await channel.DidNotReceive().BasicNackAsync(
            Arg.Any<ulong>(), Arg.Any<bool>(), Arg.Is(requeue), Arg.Any<CancellationToken>());

    [Fact]
    public async Task SettleAsync_Ack_AcksSingleDeliveryTag()
    {
        // Arrange
        await using RabbitMqTransportAdapter adapter = CreateAdapter();
        IChannel channel = RegisterChannel(adapter);
        using InboundMessage message = CreateMessage();

        // Act
        await adapter.SettleAsync(SettlementAction.Ack, message, CancellationToken.None);

        // Assert
        await channel.Received(1).BasicAckAsync(Arg.Is(DeliveryTag), Arg.Is(false), Arg.Any<CancellationToken>());
        await channel.DidNotReceive().BasicNackAsync(
            Arg.Any<ulong>(), Arg.Any<bool>(), Arg.Any<bool>(), Arg.Any<CancellationToken>());
        await channel.DidNotReceive().BasicRejectAsync(
            Arg.Any<ulong>(), Arg.Any<bool>(), Arg.Any<CancellationToken>());
    }

    /// <summary>
    /// Nack without requeue. Note: without a dead-letter exchange configured on the queue the broker discards
    /// the message; this test pins only the adapter behavior, not the broker configuration.
    /// </summary>
    [Fact]
    public async Task SettleAsync_Nack_NacksWithoutRequeue()
    {
        // Arrange
        await using RabbitMqTransportAdapter adapter = CreateAdapter();
        IChannel channel = RegisterChannel(adapter);
        using InboundMessage message = CreateMessage();

        // Act
        await adapter.SettleAsync(SettlementAction.Nack, message, CancellationToken.None);

        // Assert
        await channel.Received(1).BasicNackAsync(
            Arg.Is(DeliveryTag), Arg.Is(false), Arg.Is(false), Arg.Any<CancellationToken>());
        await AssertNoNackAsync(channel, requeue: true);
        await channel.DidNotReceive().BasicAckAsync(
            Arg.Any<ulong>(), Arg.Any<bool>(), Arg.Any<CancellationToken>());
    }

    /// <summary>
    /// Reject without requeue. Note: without a dead-letter exchange configured on the queue the broker discards
    /// the message; this test pins only the adapter behavior, not the broker configuration.
    /// </summary>
    [Fact]
    public async Task SettleAsync_Reject_RejectsWithoutRequeue()
    {
        // Arrange
        await using RabbitMqTransportAdapter adapter = CreateAdapter();
        IChannel channel = RegisterChannel(adapter);
        using InboundMessage message = CreateMessage();

        // Act
        await adapter.SettleAsync(SettlementAction.Reject, message, CancellationToken.None);

        // Assert
        await channel.Received(1).BasicRejectAsync(Arg.Is(DeliveryTag), Arg.Is(false), Arg.Any<CancellationToken>());
        await channel.DidNotReceive().BasicRejectAsync(
            Arg.Any<ulong>(), Arg.Is(true), Arg.Any<CancellationToken>());
        await channel.DidNotReceive().BasicAckAsync(
            Arg.Any<ulong>(), Arg.Any<bool>(), Arg.Any<CancellationToken>());
        await channel.DidNotReceive().BasicNackAsync(
            Arg.Any<ulong>(), Arg.Any<bool>(), Arg.Any<bool>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task SettleAsync_RequeueWithoutActiveConsumer_NacksWithRequeue()
    {
        // Arrange — a channel is registered but no consumer, so the cancel-before-nack branch is not taken.
        await using RabbitMqTransportAdapter adapter = CreateAdapter();
        IChannel channel = RegisterChannel(adapter);
        using InboundMessage message = CreateMessage();

        // Act
        await adapter.SettleAsync(SettlementAction.Requeue, message, CancellationToken.None);

        // Assert
        await channel.Received(1).BasicNackAsync(
            Arg.Is(DeliveryTag), Arg.Is(false), Arg.Is(true), Arg.Any<CancellationToken>());
        await AssertNoNackAsync(channel, requeue: false);
    }

    /// <summary>
    /// With <c>DeferEnabled = true</c> the adapter performs a nack without requeue; the message later returns
    /// through the DLQ + TTL topology. If that topology is not deployed, the message is dead-lettered or dropped
    /// by the broker and does not come back. This test pins only the adapter behavior, not the broker topology.
    /// </summary>
    [Fact]
    public async Task SettleAsync_DeferWhenEnabled_NacksWithoutRequeue()
    {
        // Arrange
        await using RabbitMqTransportAdapter adapter = CreateAdapter(deferEnabled: true);
        IChannel channel = RegisterChannel(adapter);
        using InboundMessage message = CreateMessage();

        // Act
        await adapter.SettleAsync(SettlementAction.Defer, message, CancellationToken.None);

        // Assert
        await channel.Received(1).BasicNackAsync(
            Arg.Is(DeliveryTag), Arg.Is(false), Arg.Is(false), Arg.Any<CancellationToken>());
        await AssertNoNackAsync(channel, requeue: true);
    }

    [Fact]
    public async Task SettleAsync_DeferWhenDisabled_ThrowsNotSupportedAndDoesNotSettle()
    {
        // Arrange — the channel is registered so that the Defer gate (not channel resolution) is what fails.
        await using RabbitMqTransportAdapter adapter = CreateAdapter(deferEnabled: false);
        IChannel channel = RegisterChannel(adapter);
        using InboundMessage message = CreateMessage();

        // Act
        Func<Task> act = () => adapter.SettleAsync(SettlementAction.Defer, message, CancellationToken.None);

        // Assert
        await act.Should().ThrowAsync<NotSupportedException>();
        AssertNoSettlement(channel);
    }

    [Fact]
    public async Task SettleAsync_UnknownAction_ThrowsArgumentOutOfRangeAndDoesNotSettle()
    {
        // Arrange — the channel is registered so that the action switch (not channel resolution) is what fails.
        await using RabbitMqTransportAdapter adapter = CreateAdapter();
        IChannel channel = RegisterChannel(adapter);
        using InboundMessage message = CreateMessage();
        var unknownAction = (SettlementAction)999;

        // Act
        Func<Task> act = () => adapter.SettleAsync(unknownAction, message, CancellationToken.None);

        // Assert
        await act.Should().ThrowAsync<ArgumentOutOfRangeException>();
        AssertNoSettlement(channel);
    }

    [Fact]
    public async Task SettleAsync_NullMessage_ThrowsArgumentNull()
    {
        // Arrange
        await using RabbitMqTransportAdapter adapter = CreateAdapter();
        IChannel channel = RegisterChannel(adapter);

        // Act
        Func<Task> act = () => adapter.SettleAsync(SettlementAction.Ack, null!, CancellationToken.None);

        // Assert
        await act.Should().ThrowAsync<ArgumentNullException>();
        AssertNoSettlement(channel);
    }

    [Fact]
    public async Task SettleAsync_AfterDispose_ThrowsObjectDisposedAndDoesNotSettle()
    {
        // Arrange — the channel is registered before dispose; the adapter is disposed explicitly (no await using).
        RabbitMqTransportAdapter adapter = CreateAdapter();
        IChannel channel = RegisterChannel(adapter);
        using InboundMessage message = CreateMessage();
        await adapter.DisposeAsync();

        // Act
        Func<Task> act = () => adapter.SettleAsync(SettlementAction.Ack, message, CancellationToken.None);

        // Assert
        await act.Should().ThrowExactlyAsync<ObjectDisposedException>();
        AssertNoSettlement(channel);
    }

    [Theory]
    [InlineData(SettlementAction.Ack)]
    [InlineData(SettlementAction.Nack)]
    [InlineData(SettlementAction.Reject)]
    [InlineData(SettlementAction.Requeue)]
    [InlineData(SettlementAction.Defer)]
    public async Task SettleAsync_WithCancellationToken_PassesTokenToChannel(SettlementAction action)
    {
        // Arrange — DeferEnabled is required so that the Defer case reaches the channel.
        await using RabbitMqTransportAdapter adapter = CreateAdapter(deferEnabled: true);
        IChannel channel = RegisterChannel(adapter);
        using InboundMessage message = CreateMessage();
        using var cts = new CancellationTokenSource();
        CancellationToken token = cts.Token;

        // Act
        await adapter.SettleAsync(action, message, token);

        // Assert — exactly one settlement call, and its last argument is the caller's token.
        NSubstitute.Core.ICall call = SettlementCalls(channel).Should().ContainSingle().Which;
        object?[] arguments = call.GetArguments();
        arguments[^1].Should().Be(token);
    }
}
