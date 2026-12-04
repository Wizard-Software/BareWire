#pragma warning disable CA2012 // NSubstitute .Returns() on ValueTask is a known false positive
using AwesomeAssertions;
using BareWire.Transport.RabbitMQ.Internal;
using NSubstitute;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;
using RabbitMQ.Client.Exceptions;

namespace BareWire.UnitTests.Transport.RabbitMq;

public sealed class ConfirmedPublisherTests
{
    private static readonly string[] ForbiddenChannelCalls = ["CloseAsync", "DisposeAsync", "Dispose", "AbortAsync"];

    private static IChannel CreateChannel(ValueTask publishResult)
    {
        IChannel channel = Substitute.For<IChannel>();
        channel.BasicPublishAsync(
                Arg.Any<string>(), Arg.Any<string>(), Arg.Any<bool>(), Arg.Any<BasicProperties>(),
                Arg.Any<ReadOnlyMemory<byte>>(), Arg.Any<CancellationToken>())
            .Returns(_ => publishResult);
        return channel;
    }

    private static IChannel CreateFailingChannel(Exception exception) =>
        CreateChannel(ValueTask.FromException(exception));

    // Mimics a broker client that observes the token handed to the publish.
    private static IChannel CreateCancellingChannel()
    {
        IChannel channel = Substitute.For<IChannel>();
        channel.BasicPublishAsync(
                Arg.Any<string>(), Arg.Any<string>(), Arg.Any<bool>(), Arg.Any<BasicProperties>(),
                Arg.Any<ReadOnlyMemory<byte>>(), Arg.Any<CancellationToken>())
            .Returns(ci => ValueTask.FromException(new OperationCanceledException(ci.ArgAt<CancellationToken>(5))));
        return channel;
    }

    private static ShutdownEventArgs CreateShutdown() => new(ShutdownInitiator.Peer, 320, "closed");

    private static Task<ConfirmedPublishOutcome> Publish(
        IChannel channel,
        string exchange = "dlx",
        CancellationToken confirmTimeoutToken = default,
        CancellationToken cancellationToken = default) =>
        ConfirmedPublisher.PublishAsync(
            channel, exchange, "dlq", new BasicProperties(), ReadOnlyMemory<byte>.Empty,
            confirmTimeoutToken, cancellationToken);

    [Fact]
    public async Task PublishAsync_WhenBrokerConfirms_ReturnsConfirmedAndPublishesMandatory()
    {
        IChannel channel = CreateChannel(publishResult: ValueTask.CompletedTask);
        ReadOnlyMemory<byte> body = new byte[] { 1, 2, 3 };

        ConfirmedPublishOutcome outcome = await ConfirmedPublisher.PublishAsync(
            channel, "dlx", "dlq", new BasicProperties(), body,
            confirmTimeoutToken: default, CancellationToken.None);

        outcome.Should().Be(ConfirmedPublishOutcome.Confirmed);
        await channel.Received(1).BasicPublishAsync(
            "dlx", "dlq", true, Arg.Any<BasicProperties>(), Arg.Any<ReadOnlyMemory<byte>>(),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task PublishAsync_WhenBothTokensCancelled_PropagatesStopCancellation()
    {
        IChannel channel = CreateCancellingChannel();
        CancellationToken stop = new(canceled: true);
        CancellationToken timeout = new(canceled: true);

        Func<Task> act = () => ConfirmedPublisher.PublishAsync(
            channel, "dlx", "dlq", new BasicProperties(), ReadOnlyMemory<byte>.Empty, timeout, stop);

        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task PublishAsync_WhenBrokerReturns_ReturnsReturned()
    {
        IChannel channel = CreateFailingChannel(new PublishException(1UL, isReturn: true));

        ConfirmedPublishOutcome outcome = await Publish(channel);

        outcome.Should().Be(ConfirmedPublishOutcome.Returned);
    }

    [Fact]
    public async Task PublishAsync_WhenBrokerNacks_ReturnsNacked()
    {
        IChannel channel = CreateFailingChannel(new PublishException(1UL, isReturn: false));

        ConfirmedPublishOutcome outcome = await Publish(channel);

        outcome.Should().Be(ConfirmedPublishOutcome.Nacked);
    }

    [Fact]
    public async Task PublishAsync_WhenChannelAlreadyClosed_ReturnsChannelClosed()
    {
        IChannel channel = CreateFailingChannel(new AlreadyClosedException(CreateShutdown()));

        ConfirmedPublishOutcome outcome = await Publish(channel);

        outcome.Should().Be(ConfirmedPublishOutcome.ChannelClosed);
    }

    [Fact]
    public async Task PublishAsync_WhenOperationInterrupted_ReturnsChannelClosed()
    {
        IChannel channel = CreateFailingChannel(new OperationInterruptedException(CreateShutdown()));

        ConfirmedPublishOutcome outcome = await Publish(channel);

        outcome.Should().Be(ConfirmedPublishOutcome.ChannelClosed);
    }

    [Fact]
    public async Task PublishAsync_WhenUnexpectedFailure_ReturnsAmbiguous()
    {
        IChannel channel = CreateFailingChannel(new InvalidOperationException("boom"));

        ConfirmedPublishOutcome outcome = await Publish(channel);

        outcome.Should().Be(ConfirmedPublishOutcome.Ambiguous);
    }

    [Fact]
    public async Task PublishAsync_WhenTimeoutTokenCancelled_ReturnsTimedOut()
    {
        IChannel channel = CreateCancellingChannel();
        CancellationToken timeout = new(canceled: true);

        ConfirmedPublishOutcome outcome = await Publish(channel, confirmTimeoutToken: timeout);

        outcome.Should().Be(ConfirmedPublishOutcome.TimedOut);
    }

    [Fact]
    public async Task PublishAsync_WhenCallerCancelsWithLiveTimeoutToken_PropagatesOperationCanceled()
    {
        IChannel channel = CreateCancellingChannel();
        using var timeoutSource = new CancellationTokenSource();
        CancellationToken timeout = timeoutSource.Token;
        CancellationToken stop = new(canceled: true);

        Func<Task> act = () => Publish(channel, confirmTimeoutToken: timeout, cancellationToken: stop);

        timeout.CanBeCanceled.Should().BeTrue();
        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task PublishAsync_WhenCancelledByNeitherToken_PropagatesOperationCanceled()
    {
        IChannel channel = CreateFailingChannel(new OperationCanceledException());
        using var timeoutSource = new CancellationTokenSource();
        using var stopSource = new CancellationTokenSource();

        Func<Task> act = () => Publish(
            channel, confirmTimeoutToken: timeoutSource.Token, cancellationToken: stopSource.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task PublishAsync_WhenTimeoutTokenCanBeCancelled_PassesItToPublish()
    {
        IChannel channel = CreateChannel(publishResult: ValueTask.CompletedTask);
        using var timeoutSource = new CancellationTokenSource();
        using var stopSource = new CancellationTokenSource();
        CancellationToken timeoutToken = timeoutSource.Token;

        await Publish(channel, confirmTimeoutToken: timeoutToken, cancellationToken: stopSource.Token);

        await channel.Received(1).BasicPublishAsync(
            Arg.Any<string>(), Arg.Any<string>(), Arg.Any<bool>(), Arg.Any<BasicProperties>(),
            Arg.Any<ReadOnlyMemory<byte>>(), Arg.Is<CancellationToken>(t => t == timeoutToken));
    }

    [Fact]
    public async Task PublishAsync_WhenTimeoutTokenIsDefault_PassesStopTokenToPublish()
    {
        IChannel channel = CreateChannel(publishResult: ValueTask.CompletedTask);
        using var stopSource = new CancellationTokenSource();
        CancellationToken stopToken = stopSource.Token;

        await Publish(channel, confirmTimeoutToken: default, cancellationToken: stopToken);

        await channel.Received(1).BasicPublishAsync(
            Arg.Any<string>(), Arg.Any<string>(), Arg.Any<bool>(), Arg.Any<BasicProperties>(),
            Arg.Any<ReadOnlyMemory<byte>>(), Arg.Is<CancellationToken>(t => t == stopToken));
    }

    [Fact]
    public async Task PublishAsync_Always_LeavesChannelOpenForCaller()
    {
        IChannel channel = CreateChannel(publishResult: ValueTask.CompletedTask);

        await Publish(channel);

        channel.ReceivedCalls()
            .Select(call => call.GetMethodInfo().Name)
            .Where(name => ForbiddenChannelCalls.Contains(name))
            .Should().BeEmpty();
    }

    [Fact]
    public async Task PublishAsync_WhenChannelIsNull_ThrowsArgumentNullException()
    {
        Func<Task> act = () => ConfirmedPublisher.PublishAsync(
            null!, "dlx", "dlq", new BasicProperties(), ReadOnlyMemory<byte>.Empty, default, CancellationToken.None);

        await act.Should().ThrowAsync<ArgumentNullException>();
    }

    [Fact]
    public async Task PublishAsync_WhenExchangeIsEmpty_PublishesToDefaultExchange()
    {
        IChannel channel = CreateChannel(publishResult: ValueTask.CompletedTask);

        ConfirmedPublishOutcome outcome = await Publish(channel, exchange: "");

        outcome.Should().Be(ConfirmedPublishOutcome.Confirmed);
        await channel.Received(1).BasicPublishAsync(
            "", "dlq", true, Arg.Any<BasicProperties>(), Arg.Any<ReadOnlyMemory<byte>>(),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public void DefaultOutcome_IsAmbiguous()
    {
        default(ConfirmedPublishOutcome).Should().Be(ConfirmedPublishOutcome.Ambiguous);
    }
}
