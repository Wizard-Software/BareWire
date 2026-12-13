using System.Buffers;
using System.Globalization;
using AwesomeAssertions;
using BareWire.Abstractions;
using BareWire.Abstractions.Exceptions;
using BareWire.Abstractions.Serialization;
using BareWire.Abstractions.Transport;
using BareWire.Transport.RabbitMQ;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using RabbitMQ.Client;
using Xunit;

namespace BareWire.UnitTests.Transport.RabbitMq;

/// <summary>
/// Covers the time limit of a request: the per-call timeout, and that the limit (per call or default) covers
/// opening the channel, the publisher confirm and closing the channel, not only the wait for the response. The
/// RabbitMQ client does not stop waiting for the broker when the token of a channel open or close is cancelled, so
/// the broker double ignores those tokens as well.
/// </summary>
public sealed class RabbitMqRequestClientTimeoutTests
{
    public sealed record TestRequest(string Value);

    public sealed record TestResponse(string Result);

    private static readonly TimeSpan ShortTimeout = TimeSpan.FromMilliseconds(100);
    private static readonly TimeSpan LongTimeout = TimeSpan.FromMinutes(5);

    // Only ends a test that would otherwise hang.
    private static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(10);

    public static TheoryData<TimeSpan> InvalidTimeouts =>
        [TimeSpan.Zero, TimeSpan.FromMilliseconds(-5), Timeout.InfiniteTimeSpan, TimeSpan.MaxValue];

    private static CancellationToken TestToken => TestContext.Current.CancellationToken;

    [Fact]
    public async Task GetResponseAsync_WithTimeoutShorterThanDefault_ThrowsAfterGivenTimeout()
    {
        var broker = new BrokerDouble { Reply = ReplyMode.Never };
        await using IRequestClient<TestRequest> client = await broker.CreateClientAsync(LongTimeout);

        Func<Task> act = () => Guarded(client.GetResponseAsync<TestResponse>(new("a"), ShortTimeout, TestToken));

        RequestTimeoutException thrown = (await act.Should().ThrowAsync<RequestTimeoutException>()).Which;
        thrown.Timeout.Should().Be(ShortTimeout);
        thrown.TransportName.Should().Be("RabbitMQ");
    }

    [Fact]
    public async Task GetResponseAsync_WithTimeoutLongerThanDefault_WaitsPastTheDefault()
    {
        var broker = new BrokerDouble { Reply = ReplyMode.OnDemand };
        await using IRequestClient<TestRequest> client = await broker.CreateClientAsync(ShortTimeout);

        Task<Response<TestResponse>> pending =
            client.GetResponseAsync<TestResponse>(new("a"), LongTimeout, TestToken);
        await Task.Delay(ShortTimeout * 4, TestToken);
        broker.ReplyToAll();

        (await Guarded(pending)).Message.Result.Should().Be("ok");
    }

    [Fact]
    public async Task GetResponseAsync_WithTimeout_ExpiresTheMessageAfterTheSameTime()
    {
        var broker = new BrokerDouble();
        await using IRequestClient<TestRequest> client = await broker.CreateClientAsync(LongTimeout);

        await client.GetResponseAsync<TestResponse>(new("a"), TimeSpan.FromSeconds(7), TestToken);
        await client.GetResponseAsync<TestResponse>(new("b"), TimeSpan.FromMilliseconds(1500.2), TestToken);
        await client.GetResponseAsync<TestResponse>(new("c"), TestToken);

        // A part of a millisecond is rounded up: "0" would make the broker drop the request at once.
        broker.Expirations.Should().Equal(
            "7000", "1501", LongTimeout.TotalMilliseconds.ToString(CultureInfo.InvariantCulture));
    }

    [Fact]
    public async Task GetResponseAsync_WithTimeoutAndEnvelope_SetsTheExpirationTimeFromTheTimeout()
    {
        var serializer = new EnvelopeSerializerDouble();
        var broker = new BrokerDouble { Serializer = serializer };
        await using IRequestClient<TestRequest> client = await broker.CreateClientAsync(LongTimeout);
        TimeSpan timeout = TimeSpan.FromHours(3);

        DateTimeOffset before = DateTimeOffset.UtcNow;
        await client.GetResponseAsync<TestResponse>(new("a"), timeout, TestToken);

        serializer.ExpirationTime.Should().BeOnOrAfter(before + timeout)
            .And.BeOnOrBefore(DateTimeOffset.UtcNow + timeout);
    }

    [Theory]
    [MemberData(nameof(InvalidTimeouts))]
    public async Task GetResponseAsync_WithInvalidTimeout_ThrowsWithoutSending(TimeSpan timeout)
    {
        var broker = new BrokerDouble();
        await using IRequestClient<TestRequest> client = await broker.CreateClientAsync(LongTimeout);

        Func<Task> act = () => client.GetResponseAsync<TestResponse>(new("a"), timeout, TestToken);

        await act.Should().ThrowAsync<ArgumentOutOfRangeException>().WithParameterName(nameof(timeout));
        broker.Expirations.Should().BeEmpty();
    }

    [Fact]
    public async Task GetResponseAsync_WithTimeoutAndCallerCancels_ThrowsOperationCanceledWithTheCallersToken()
    {
        var broker = new BrokerDouble { Reply = ReplyMode.Never };
        await using IRequestClient<TestRequest> client = await broker.CreateClientAsync(LongTimeout);
        using var cts = new CancellationTokenSource(ShortTimeout);

        Func<Task> act = () => Guarded(client.GetResponseAsync<TestResponse>(new("a"), LongTimeout, cts.Token));

        (await act.Should().ThrowAsync<OperationCanceledException>()).Which.CancellationToken.Should().Be(cts.Token);
    }

    [Theory]
    [InlineData(Stage.Open)]
    [InlineData(Stage.Confirm)]
    [InlineData(Stage.Close)]
    public async Task GetResponseAsync_WhenBrokerStopsAnswering_ThrowsRequestTimeoutAfterTheDefaultTimeout(Stage stage)
    {
        var broker = new BrokerDouble { Reply = ReplyMode.Never, Silent = stage };
        await using IRequestClient<TestRequest> client = await broker.CreateClientAsync(ShortTimeout);

        Func<Task> act = () => Guarded(client.GetResponseAsync<TestResponse>(new("a"), TestToken));

        await act.Should().ThrowAsync<RequestTimeoutException>();
    }

    [Theory]
    [InlineData(Stage.Open)]
    [InlineData(Stage.Confirm)]
    [InlineData(Stage.Close)]
    public async Task GetResponseAsync_WhenBrokerStopsAnsweringAndCallerCancels_ReturnsAtOnce(Stage stage)
    {
        var broker = new BrokerDouble { Reply = ReplyMode.Never, Silent = stage };
        await using IRequestClient<TestRequest> client = await broker.CreateClientAsync(LongTimeout);
        using var cts = new CancellationTokenSource(ShortTimeout);

        Func<Task> act = () => Guarded(client.GetResponseAsync<TestResponse>(new("a"), cts.Token));

        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task GetResponseAsync_WhenChannelOpensAfterTheTimeout_ReleasesTheLateChannel()
    {
        var broker = new BrokerDouble { Silent = Stage.Open };
        await using IRequestClient<TestRequest> client = await broker.CreateClientAsync(ShortTimeout);
        Func<Task> act = () => Guarded(client.GetResponseAsync<TestResponse>(new("a"), TestToken));
        await act.Should().ThrowAsync<RequestTimeoutException>();

        broker.Answer();

        await Guarded(broker.PublishChannelDisposed);
    }

    [Theory]
    [InlineData(Stage.Open)]
    [InlineData(Stage.Close)]
    public async Task GetResponseAsync_WhenChannelIsNotReleasedYet_KeepsThePendingSlot(Stage stage)
    {
        // Otherwise short timeouts against a silent broker would pile up channels without a limit.
        var broker = new BrokerDouble { Reply = ReplyMode.Never, Silent = stage };
        await using IRequestClient<TestRequest> client =
            await broker.CreateClientAsync(ShortTimeout, maxPendingRequests: 1);
        Func<Task> act = () => Guarded(client.GetResponseAsync<TestResponse>(new("a"), TestToken));
        await act.Should().ThrowAsync<RequestTimeoutException>();

        await act.Should().ThrowAsync<BareWireTransportException>().WithMessage("*No more than 1 pending*");

        broker.Answer();
        broker.Reply = ReplyMode.Immediate;
        await Guarded(broker.PublishChannelDisposed);
        await WaitUntilSlotFreeAsync(client);
    }

    [Fact]
    public async Task GetResponseAsync_WhenTheClientLibraryGivesUpOpeningTheChannel_ThrowsTransportException()
    {
        // RabbitMQ.Client reports its own continuation timeout as a cancellation nobody asked for.
        var broker = new BrokerDouble { OpenFailure = new TaskCanceledException("continuation timeout") };
        await using IRequestClient<TestRequest> client = await broker.CreateClientAsync(LongTimeout);

        Func<Task> act = () => Guarded(client.GetResponseAsync<TestResponse>(new("a"), TestToken));

        (await act.Should().ThrowAsync<BareWireTransportException>()).Which
            .InnerException.Should().BeSameAs(broker.OpenFailure);
    }

    private static Task<T> Guarded<T>(Task<T> task) => task.WaitAsync(HangGuard, TestToken);

    private static Task Guarded(Task task) => task.WaitAsync(HangGuard, TestToken);

    private static async Task WaitUntilSlotFreeAsync(IRequestClient<TestRequest> client)
    {
        using var guard = new CancellationTokenSource(HangGuard);
        while (true)
        {
            try
            {
                await client.GetResponseAsync<TestResponse>(new("again"), LongTimeout, guard.Token);
                return;
            }
            catch (BareWireTransportException)
            {
                // The slot is released right after the channel, on another thread.
                await Task.Delay(10, guard.Token);
            }
        }
    }

    public enum Stage
    {
        None,
        Open,
        Confirm,
        Close,
    }

    private enum ReplyMode
    {
        Immediate,
        OnDemand,
        Never,
    }

    private sealed class EnvelopeSerializerDouble : IMessageSerializer, IRequestEnvelopeSerializer
    {
        public DateTimeOffset? ExpirationTime { get; private set; }

        public string ContentType => "application/json";

        public void Serialize<T>(T message, IBufferWriter<byte> output) where T : class =>
            throw new InvalidOperationException("The envelope overload is expected.");

        public void Serialize<T>(T message, in RequestEnvelopeContext context, IBufferWriter<byte> output)
            where T : class => ExpirationTime = context.ExpirationTime;
    }

    private sealed class BrokerDouble
    {
        private readonly TaskCompletionSource _answers = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _disposed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly List<string> _correlationIds = [];
        private readonly Lock _lock = new();
        private Action<string>? _replyTo;

        public ReplyMode Reply { get; set; } = ReplyMode.Immediate;

        public Stage Silent { get; init; }

        public Exception? OpenFailure { get; init; }

        public IMessageSerializer Serializer { get; init; } = CreateSerializer();

        public List<string?> Expirations { get; } = [];

        public Task PublishChannelDisposed => _disposed.Task;

        // Ends the silence: every open and close still waiting completes.
        public void Answer() => _answers.TrySetResult();

        public void ReplyToAll()
        {
            lock (_lock)
            {
                _correlationIds.ForEach(_replyTo!);
            }
        }

        public async Task<IRequestClient<TestRequest>> CreateClientAsync(
            TimeSpan defaultTimeout, int maxPendingRequests = 10)
        {
            IChannel responseChannel = Substitute.For<IChannel>();
            responseChannel
                .QueueDeclareAsync(default!, default, default, default, default, default, default, default)
                .ReturnsForAnyArgs(new QueueDeclareOk("amq.gen-test", 0, 0));

            IChannel publishChannel = CreatePublishChannel();
            IConnection connection = Substitute.For<IConnection>();
            connection
                .CreateChannelAsync(Arg.Any<CreateChannelOptions?>(), Arg.Any<CancellationToken>())
                .Returns(call => call.Arg<CreateChannelOptions?>()!.PublisherConfirmationsEnabled
                    ? OpenPublishChannelAsync(publishChannel)
                    : Task.FromResult(responseChannel));

            IMessageDeserializer deserializer = Substitute.For<IMessageDeserializer>();
            deserializer.Deserialize<TestResponse>(Arg.Any<ReadOnlySequence<byte>>()).Returns(new TestResponse("ok"));
            IDeserializerResolver deserializers = Substitute.For<IDeserializerResolver>();
            deserializers.Resolve(Arg.Any<string?>()).Returns(deserializer);

            var client = new RabbitMqRequestClient<TestRequest>(
                connection,
                Serializer,
                deserializers,
                NullLogger.Instance,
                targetExchange: string.Empty,
                routingKey: "test-queue",
                defaultTimeout,
                new Uri("amqp://localhost"),
                vhost: null,
                maxPendingRequests: maxPendingRequests);
            _replyTo = correlationId => ReplyTo(client, correlationId);
            await client.InitializeAsync(TestToken);
            return client;
        }

        private static IMessageSerializer CreateSerializer()
        {
            IMessageSerializer serializer = Substitute.For<IMessageSerializer>();
            serializer.ContentType.Returns("application/json");
            return serializer;
        }

        private async Task<IChannel> OpenPublishChannelAsync(IChannel channel)
        {
            if (OpenFailure is not null)
            {
                throw OpenFailure;
            }

            if (Silent == Stage.Open)
            {
                await _answers.Task;
            }

            return channel;
        }

        private IChannel CreatePublishChannel()
        {
            IChannel channel = Substitute.For<IChannel>();
            channel
                .CloseAsync(Arg.Any<ushort>(), Arg.Any<string>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
                .Returns(_ => Silent == Stage.Close ? _answers.Task : Task.CompletedTask);

#pragma warning disable CA2012 // NSubstitute setup, the ValueTask is not awaited here on purpose
            channel.DisposeAsync().Returns(_ =>
            {
                _disposed.TrySetResult();
                return ValueTask.CompletedTask;
            });
            channel
                .BasicPublishAsync(
                    Arg.Any<string>(),
                    Arg.Any<string>(),
                    Arg.Any<bool>(),
                    Arg.Any<BasicProperties>(),
                    Arg.Any<ReadOnlyMemory<byte>>(),
                    Arg.Any<CancellationToken>())
                .Returns(call => PublishAsync(call.Arg<BasicProperties>(), call.Arg<CancellationToken>()));
#pragma warning restore CA2012

            return channel;
        }

        private ValueTask PublishAsync(BasicProperties properties, CancellationToken cancellationToken)
        {
            lock (_lock)
            {
                Expirations.Add(properties.Expiration);
                _correlationIds.Add(properties.CorrelationId!);
            }

            if (Reply == ReplyMode.Immediate)
            {
                _replyTo!(properties.CorrelationId!);
            }

            // Waiting for the confirm is the one step the RabbitMQ client does cancel.
            return Silent == Stage.Confirm
                ? new ValueTask(_answers.Task.WaitAsync(cancellationToken))
                : ValueTask.CompletedTask;
        }

        private static void ReplyTo(RabbitMqRequestClient<TestRequest> client, string correlationId)
        {
            if (client.TryResolvePending(
                    correlationId, "application/json", ReadOnlySequence<byte>.Empty,
                    out TaskCompletionSource<InboundMessage>? pending))
            {
                pending!.TrySetResult(new InboundMessage(
                    Guid.NewGuid().ToString(),
                    new Dictionary<string, string> { ["content-type"] = "application/json" },
                    ReadOnlySequence<byte>.Empty,
                    deliveryTag: 1));
            }
        }
    }
}
