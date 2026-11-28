using System.Buffers;
using AwesomeAssertions;
using BareWire.Abstractions;
using BareWire.Abstractions.Configuration;
using BareWire.Abstractions.Transport;
using BareWire.Bus;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Xunit;

namespace BareWire.UnitTests.Core.DelayedRedelivery;

public sealed class DelayedRedeliveryStagePoisonQueryTests
{
    private static PoisonContract CreateSut(int maxDeliveryAttempts, ITransportAdapter? adapter = null)
    {
        var binding = new EndpointBinding
        {
            EndpointName = "poison-query",
            PrefetchCount = 1,
            ConcurrentMessageLimit = 1,
            Ordering = new Ordering(maxDeliveryAttempts),
            RawConsumers = [typeof(object)],
            DeadLetterExchange = "dlx",
        };

        return new PoisonContract(
            binding,
            adapter ?? Substitute.For<ITransportAdapter, IDurableParkSettlement>(),
            NullLogger.Instance);
    }

    private static InboundMessage Message(string id) =>
        new(id, new Dictionary<string, string>(), ReadOnlySequence<byte>.Empty, 1);

    [Fact]
    public void WouldParkOnNack_WhenContractDisabled_ReturnsFalse() =>
        CreateSut(0).WouldParkOnNack("m1").Should().BeFalse();

    [Fact]
    public void WouldParkOnNack_WhenThresholdOne_ReturnsTrueForNewHead() =>
        CreateSut(1).WouldParkOnNack("m1").Should().BeTrue();

    [Fact]
    public async Task WouldParkOnNack_AfterOneNackOfSameHeadWithThresholdTwo_ReturnsTrue()
    {
        ITransportAdapter adapter = Substitute.For<ITransportAdapter, IDurableParkSettlement>();
        PoisonContract sut = CreateSut(2, adapter);
        sut.WouldParkOnNack("m1").Should().BeFalse("the first failure of a new head is attempt 1 of 2");

        using InboundMessage message = Message("m1");
        await sut.HandleOutcomeAsync(
            SettlementAction.Nack, message, adapter, CancellationToken.None, CancellationToken.None);

        sut.WouldParkOnNack("m1").Should().BeTrue("the next failure of the same head is attempt 2 of 2");
    }

    [Fact]
    public async Task WouldParkOnNack_ForDifferentHead_CountsFromOne()
    {
        ITransportAdapter adapter = Substitute.For<ITransportAdapter, IDurableParkSettlement>();
        PoisonContract sut = CreateSut(2, adapter);
        using InboundMessage message = Message("m1");
        await sut.HandleOutcomeAsync(
            SettlementAction.Nack, message, adapter, CancellationToken.None, CancellationToken.None);

        sut.WouldParkOnNack("other").Should().BeFalse();
    }

    [Theory]
    [InlineData("")]
    [InlineData(null)]
    public void WouldParkOnNack_EmptyMessageId_ReturnsFalse(string? messageId) =>
        CreateSut(1).WouldParkOnNack(messageId).Should().BeFalse();

    [Fact]
    public async Task WouldParkOnNack_CalledRepeatedly_DoesNotChangeParkingOutcome()
    {
        ITransportAdapter adapter = Substitute.For<ITransportAdapter, IDurableParkSettlement>();
        var park = (IDurableParkSettlement)adapter;
        park.ParkHeadDurablyAsync(
                Arg.Any<InboundMessage>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(new DurableSettlementResult(true, null)));
        PoisonContract sut = CreateSut(2, adapter);

        for (int i = 0; i < 3; i++)
        {
            sut.WouldParkOnNack("m1").Should().BeFalse();
        }

        using InboundMessage message = Message("m1");
        await sut.HandleOutcomeAsync(
            SettlementAction.Nack, message, adapter, CancellationToken.None, CancellationToken.None);
        await park.DidNotReceiveWithAnyArgs().ParkHeadDurablyAsync(default!, default!, default!, default);

        await sut.HandleOutcomeAsync(
            SettlementAction.Nack, message, adapter, CancellationToken.None, CancellationToken.None);
        await park.ReceivedWithAnyArgs(1).ParkHeadDurablyAsync(default!, default!, default!, default);
    }

    private sealed class Ordering(int maxDeliveryAttempts) : IConsumerOrderingConfiguration
    {
        public string? HeaderName => "ordering-key";
        public Delegate? Selector => null;
        public Type? SelectorMessageType => null;
        public bool UseCorrelationId => false;
        public int? Concurrency => null;
        public ConsumerOrderingStrategy Strategy => ConsumerOrderingStrategy.LocalPartitioned;
        public TransportAffinity TransportAffinity => TransportAffinity.None;
        public int MaxDeliveryAttempts { get; } = maxDeliveryAttempts;
    }
}
