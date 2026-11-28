#pragma warning disable CA2012 // NSubstitute .Returns()/Received on ValueTask is a known false positive
using System.Buffers;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Reflection;
using System.Threading.Channels;
using AwesomeAssertions;
using BareWire.Abstractions;
using BareWire.Abstractions.Transport;
using BareWire.DelayedRedelivery;
using BareWire.Transport.RabbitMQ;
using BareWire.Transport.RabbitMQ.Internal;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using RabbitMQ.Client;
using RabbitMQ.Client.Exceptions;
using Xunit;

namespace BareWire.UnitTests.Transport.RabbitMq;

/// <summary>
/// Composes the core <c>DelayedRedeliveryStage</c> with the real RabbitMQ adapter over a fake channel and pins how
/// the broker outcome of the delayed copy settles the original: confirm acknowledges, a negative confirm or a
/// returned copy rejects, and an unanswered confirm requeues after a backoff.
/// </summary>
public sealed class RabbitMqDelayedRedeliveryStageOutcomeTests
{
    private const string Endpoint = "orders";
    private static readonly TimeSpan LevelOneDelay = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(5);

    private sealed class Rig : IAsyncDisposable
    {
        internal Rig(Func<IChannel> channel)
        {
            Time = new FakeTimeProvider();
            var options = new RabbitMqTransportOptions
            {
                ConnectionString = "amqp://guest:guest@rabbit.example:5672/",
                DelayedRedeliveryConfirmTimeout = TimeSpan.FromSeconds(5),
            };
            Adapter = new RabbitMqTransportAdapter(
                options, NullLogger<RabbitMqTransportAdapter>.Instance, headerMapper: null, timeProvider: Time);
            IChannel confirmChannel = channel();
            Adapter.CreateDelayedRedeliveryChannel = _ => Task.FromResult(confirmChannel);
            ((ConcurrentDictionary<string, RabbitMqConsumer>)typeof(RabbitMqTransportAdapter)
                .GetField("_activeConsumers", BindingFlags.NonPublic | BindingFlags.Instance)!
                .GetValue(Adapter)!)["c1"] = new RabbitMqConsumer(
                    Substitute.For<IChannel>(),
                    Channel.CreateBounded<InboundMessage>(1),
                    new RabbitMqHeaderMapper(),
                    "c1")
                {
                    EndpointName = Endpoint,
                };

            var configurator = new DelayedRedeliveryConfigurator();
            configurator.Intervals(LevelOneDelay);
            Stage = new DelayedRedeliveryStage(
                configurator.Build(),
                Adapter,
                Endpoint,
                (_, _) => Task.CompletedTask,
                NullLogger.Instance,
                Time);
        }

        internal RabbitMqTransportAdapter Adapter { get; }

        internal FakeTimeProvider Time { get; }

        internal DelayedRedeliveryStage Stage { get; }

        internal static InboundMessage Message() => new(
            "msg-1",
            new Dictionary<string, string> { ["BW-ConsumerChannelId"] = "c1" },
            new ReadOnlySequence<byte>(new byte[] { 1, 2, 3 }),
            7);

        internal ValueTask<SettlementAction> SettleAsync(InboundMessage message) =>
            Stage.SettleFailureAsync(message, null, new InvalidOperationException("consumer failed"), false, CancellationToken.None);

        public ValueTask DisposeAsync() => Adapter.DisposeAsync();
    }

    private static IChannel CreateChannel(Func<CancellationToken, ValueTask> publish)
    {
        IChannel channel = Substitute.For<IChannel>();
        channel.IsOpen.Returns(true);
        channel.CloseAsync(Arg.Any<ushort>(), Arg.Any<string>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(Task.CompletedTask);
        channel.DisposeAsync().Returns(_ => ValueTask.CompletedTask);
        channel.BasicPublishAsync(
                Arg.Any<string>(), Arg.Any<string>(), Arg.Any<bool>(), Arg.Any<BasicProperties>(),
                Arg.Any<ReadOnlyMemory<byte>>(), Arg.Any<CancellationToken>())
            .Returns(call => publish(call.ArgAt<CancellationToken>(5)));
        return channel;
    }

    [Fact]
    public async Task SettleFailure_WhenBrokerConfirms_ReturnsAck()
    {
        await using var rig = new Rig(() => CreateChannel(_ => ValueTask.CompletedTask));
        using InboundMessage message = Rig.Message();

        SettlementAction action = await rig.SettleAsync(message);

        action.Should().Be(SettlementAction.Ack);
    }

    [Fact]
    public async Task SettleFailure_WhenBrokerNacks_ReturnsReject()
    {
        await using var rig = new Rig(
            () => CreateChannel(_ => ValueTask.FromException(new PublishException(1UL, isReturn: false))));
        using InboundMessage message = Rig.Message();

        SettlementAction action = await rig.SettleAsync(message);

        action.Should().Be(SettlementAction.Reject);
    }

    [Fact]
    public async Task SettleFailure_WhenReturnedUnroutable_ReturnsReject()
    {
        await using var rig = new Rig(
            () => CreateChannel(_ => ValueTask.FromException(new PublishException(1UL, isReturn: true))));
        using InboundMessage message = Rig.Message();

        SettlementAction action = await rig.SettleAsync(message);

        action.Should().Be(SettlementAction.Reject);
    }

    [Fact]
    public async Task SettleFailure_WhenConfirmTimesOut_ReturnsRequeue()
    {
        await using var rig = new Rig(() => CreateChannel(ct => new ValueTask(Task.Delay(Timeout.Infinite, ct))));
        using InboundMessage message = Rig.Message();

        Task<SettlementAction> settle = rig.SettleAsync(message).AsTask();
        var stopwatch = Stopwatch.StartNew();
        while (!settle.IsCompleted && stopwatch.Elapsed < HangGuard)
        {
            rig.Time.Advance(TimeSpan.FromSeconds(1)); // the 5 s confirm timeout, then the 2 s backoff
            await Task.Delay(10);
        }

        settle.IsCompleted.Should().BeTrue();
        (await settle).Should().Be(SettlementAction.Requeue);
    }
}
