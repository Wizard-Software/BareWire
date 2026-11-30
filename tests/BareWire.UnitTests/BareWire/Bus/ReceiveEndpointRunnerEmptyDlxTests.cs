using System.Buffers;
using System.Runtime.CompilerServices;
using System.Threading.Channels;
using AwesomeAssertions;
using BareWire.Abstractions;
using BareWire.Abstractions.Configuration;
using BareWire.Abstractions.Pipeline;
using BareWire.Abstractions.Serialization;
using BareWire.Abstractions.Transport;
using BareWire.Bus;
using BareWire.FlowControl;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace BareWire.UnitTests.Core.Bus;

/// <summary>
/// A binding whose dead-letter exchange is the empty string (the broker's default exchange) dead-letters on
/// Nack, so the runner must not report the message as lost.
/// </summary>
public sealed class ReceiveEndpointRunnerEmptyDlxTests
{
    private const string EndpointName = "empty-dlx-endpoint";

    [Theory]
    [InlineData("", false)]
    [InlineData("test-dlx", false)]
    [InlineData(null, true)]
    public async Task RunAsync_ConsumerThrows_LogsMessageLostWarningOnlyWhenNoDlxDeclared(
        string? deadLetterExchange, bool expectWarning)
    {
        Channel<InboundMessage> channel = Channel.CreateBounded<InboundMessage>(
            new BoundedChannelOptions(8) { SingleWriter = false, SingleReader = true });

        ITransportAdapter adapter = Substitute.For<ITransportAdapter>();
        adapter.TransportName.Returns("test");
        adapter.ConsumeAsync(
                Arg.Any<string>(), Arg.Any<FlowControlOptions>(), Arg.Any<CancellationToken>())
            .Returns(callInfo => ReadAsync(channel.Reader, callInfo.ArgAt<CancellationToken>(2)));
        adapter.SettleAsync(
                Arg.Any<SettlementAction>(), Arg.Any<InboundMessage>(), Arg.Any<CancellationToken>())
            .Returns(Task.CompletedTask);

        IMessageDeserializer deserializer = Substitute.For<IMessageDeserializer>();
        deserializer.ContentType.Returns("application/json");
        IDeserializerResolver deserializerResolver = Substitute.For<IDeserializerResolver>();
        deserializerResolver.Resolve(Arg.Any<string?>()).Returns(deserializer);

        IServiceScopeFactory scopeFactory = Substitute.For<IServiceScopeFactory>();
        IServiceScope scope = Substitute.For<IServiceScope>();
        IServiceProvider provider = Substitute.For<IServiceProvider>();
        scopeFactory.CreateScope().Returns(scope);
        scope.ServiceProvider.Returns(provider);
        provider.GetService(typeof(ThrowingRawConsumer)).Returns(new ThrowingRawConsumer());
        provider.GetService(typeof(IEnumerable<IMessageMiddleware>)).Returns(Array.Empty<IMessageMiddleware>());

        EndpointBinding binding = new()
        {
            EndpointName = EndpointName,
            PrefetchCount = 4,
            Consumers = [],
            RawConsumers = [typeof(ThrowingRawConsumer)],
            RetryCount = 0,
            RetryInterval = TimeSpan.Zero,
            DeadLetterExchange = deadLetterExchange,
            DeadLetterRoutingKey = deadLetterExchange is "" ? "parked" : null,
        };

        ILogger logger = Substitute.For<ILogger>();
        logger.IsEnabled(Arg.Any<LogLevel>()).Returns(true);

        ReceiveEndpointRunner runner = new(
            binding,
            adapter,
            deserializerResolver,
            Substitute.For<IPublishEndpoint>(),
            Substitute.For<ISendEndpointProvider>(),
            scopeFactory,
            new FlowController(NullLogger<FlowController>.Instance),
            new NullInstrumentation(),
            logger,
            loggerFactory: NullLoggerFactory.Instance);

        using CancellationTokenSource cts = new(TimeSpan.FromSeconds(5));
        await channel.Writer.WriteAsync(
            new InboundMessage("msg-1", new Dictionary<string, string>(), new ReadOnlySequence<byte>(new byte[8]), 1UL),
            cts.Token);
        channel.Writer.Complete();

        await runner.RunAsync(cts.Token);

        bool warned = logger.ReceivedCalls().Any(c =>
            c.GetMethodInfo().Name == nameof(ILogger.Log)
            && c.GetArguments()[0] is LogLevel.Warning
            && c.GetArguments()[2]?.ToString()?.Contains("no dead-letter destination configured") == true);
        warned.Should().Be(expectWarning);
    }

    private static async IAsyncEnumerable<InboundMessage> ReadAsync(
        ChannelReader<InboundMessage> reader,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await foreach (InboundMessage msg in reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
        {
            yield return msg;
        }
    }
}
