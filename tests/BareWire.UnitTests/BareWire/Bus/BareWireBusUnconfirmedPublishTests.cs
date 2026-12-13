using System.Runtime.CompilerServices;
using AwesomeAssertions;
using BareWire.Abstractions;
using BareWire.Abstractions.Exceptions;
using BareWire.Abstractions.Observability;
using BareWire.Abstractions.Serialization;
using BareWire.Abstractions.Topology;
using BareWire.Abstractions.Transport;
using BareWire.Bus;
using BareWire.FlowControl;
using BareWire.Pipeline;
using BareWire.Serialization;
using BareWire.UnitTests.Transport.InMemory;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace BareWire.UnitTests.Core.Bus;

/// <summary>
/// A message the transport reports as not confirmed: the publisher loop sends it again only when the transport marks
/// the result as retryable, at most three times in total, and a message that stays unconfirmed is logged and counted.
/// Messages of the same batch that were confirmed are never sent again, and later messages wait for the retry, so the
/// order never changes.
/// </summary>
public sealed class BareWireBusUnconfirmedPublishTests
{
    private static readonly TimeSpan Guard = TimeSpan.FromSeconds(10);

    private static readonly SendResult Confirmed = new(IsConfirmed: true, DeliveryTag: 1);
    private static readonly SendResult Rejected = new(IsConfirmed: false, DeliveryTag: 1);
    private static readonly SendResult Nacked = new(IsConfirmed: false, DeliveryTag: 1) { IsRetryable = true };

    [Fact]
    public async Task PublisherLoop_WhenAMessageIsRejected_LogsItsRoutingKeyAndCountsItOnce()
    {
        // Arrange
        await using Fixture fixture = new((message, _) => message == "b" ? Rejected : Confirmed);

        // Act
        await fixture.SendBatchAndStopAsync("a", "b", "c");

        // Assert
        fixture.Transport.Batches.Should().ContainSingle().Which.Should().Equal("a", "b", "c");
        string error = fixture.Log.Entries.Should().ContainSingle(e => e.Level >= LogLevel.Warning).Which.Message;
        error.Should().Contain("'unknown'").And.Contain("'key-b'");
        fixture.Log.Entries.Should().ContainSingle(e => e.Level == LogLevel.Error);
        fixture.Instrumentation.Received(1).RecordPublishRejected(Arg.Any<string>(), Arg.Any<string>());
        fixture.Instrumentation.Received(1).RecordPublishRejected("key-b", "unknown");
    }

    [Fact]
    public async Task PublisherLoop_WhenATypedPublishIsRejected_LogsAndCountsItsType()
    {
        // Arrange
        await using Fixture fixture = new((_, _) => Rejected);

        // Act
        await fixture.Bus.PublishAsync(new BusTestMessage("p"), TestContext.Current.CancellationToken);
        fixture.Bus.StartPublishing();
        await fixture.Transport.WaitForBatchesAsync(1);
        await fixture.Bus.DisposeAsync();

        // Assert
        fixture.Log.Entries.Should().ContainSingle(e => e.Level == LogLevel.Error)
            .Which.Message.Should().Contain($"'{nameof(BusTestMessage)}'");
        fixture.Instrumentation.Received(1).RecordPublishRejected(Arg.Any<string>(), nameof(BusTestMessage));
    }

    [Fact]
    public async Task PublisherLoop_WhenManyMessagesOfOneKindAreRejected_LogsOnceAndCountsEach()
    {
        // Arrange — one entry per message would flood the log while a destination is full.
        await using Fixture fixture = new((_, _) => Rejected);

        // Act
        await fixture.SendBatchAndStopAsync("b", "b", "b");

        // Assert
        fixture.Log.Entries.Should().ContainSingle(e => e.Level == LogLevel.Error)
            .Which.Message.Should().Contain("3 message(s)");
        fixture.Instrumentation.Received(3).RecordPublishRejected("key-b", "unknown");
    }

    [Fact]
    public async Task PublisherLoop_WhenAMessageIsNackedOnce_ResumesTheBatchFromThatMessage()
    {
        // Arrange
        await using Fixture fixture = new((message, attempt) => message == "b" && attempt == 1 ? Nacked : Confirmed);

        // Act
        await fixture.SendBatchAndStopAsync("a", "b", "c");

        // Assert
        fixture.Transport.Batches.Should().HaveCount(2);
        fixture.Transport.Batches[0].Should().Equal("a", "b");
        fixture.Transport.Batches[1].Should().Equal("b", "c");
        fixture.Transport.Delivered.Should().Equal("a", "b", "c");
        fixture.Log.Entries.Should().NotContain(e => e.Level == LogLevel.Error);
        fixture.Instrumentation.DidNotReceive().RecordPublishRejected(Arg.Any<string>(), Arg.Any<string>());
    }

    [Fact]
    public async Task PublisherLoop_WhenAMessageIsAlwaysNacked_GivesUpAfterThreeAttemptsAndAdvances()
    {
        // Arrange
        await using Fixture fixture = new((message, _) => message == "b" ? Nacked : Confirmed);

        // Act
        fixture.Bus.StartPublishing();
        await fixture.SendAsync("b");
        await fixture.Transport.WaitForBatchesAsync(3);
        await fixture.SendAsync("next");
        await fixture.Transport.WaitForBatchesAsync(4);
        await fixture.Bus.DisposeAsync();

        // Assert
        fixture.Transport.Batches.SelectMany(b => b).Should().Equal("b", "b", "b", "next");
        fixture.Log.Entries.Should().ContainSingle(e => e.Level == LogLevel.Error)
            .Which.Message.Should().Contain("'unknown'").And.Contain("3 batch attempt(s)");
        fixture.Instrumentation.Received(1).RecordPublishRejected("key-b", "unknown");
    }

    [Fact]
    public async Task PublisherLoop_WhenSeveralMessagesAreNacked_KeepsTheOrder()
    {
        // Arrange
        await using Fixture fixture = new(
            (message, attempt) => message is "b" or "c" && attempt == 1 ? Nacked : Confirmed);

        // Act
        await fixture.SendBatchAndStopAsync("a", "b", "c", "d");

        // Assert
        fixture.Transport.Delivered.Should().Equal("a", "b", "c", "d");
        fixture.Instrumentation.DidNotReceive().RecordPublishRejected(Arg.Any<string>(), Arg.Any<string>());
    }

    [Fact]
    public async Task PublisherLoop_WhenAMessageIsAlwaysNacked_SendsTheMessagesBehindItInTheLastAttempt()
    {
        // Arrange — the messages held back must not be lost together with the refused one.
        await using Fixture fixture = new((message, _) => message == "b" ? Nacked : Confirmed);

        // Act
        await fixture.SendBatchAndStopAsync("a", "b", "c", "d");

        // Assert
        fixture.Transport.Batches.Should().HaveCount(3);
        fixture.Transport.Batches[2].Should().Equal("b", "c", "d");
        fixture.Transport.Delivered.Should().Equal("a", "c", "d");
        fixture.Instrumentation.Received(1).RecordPublishRejected(Arg.Any<string>(), Arg.Any<string>());
        fixture.Instrumentation.Received(1).RecordPublishRejected("key-b", "unknown");
    }

    [Fact]
    public async Task PublisherLoop_WhenABatchMixesNackAndRejection_DoesNotRetryTheRejectedMessage()
    {
        // Arrange
        await using Fixture fixture = new((message, attempt) => message switch
        {
            "nacked" when attempt == 1 => Nacked,
            "rejected" => Rejected,
            _ => Confirmed,
        });

        // Act
        await fixture.SendBatchAndStopAsync("nacked", "rejected", "ok");

        // Assert
        fixture.Transport.Batches.Should().HaveCount(2);
        fixture.Transport.Batches[0].Should().Equal("nacked");
        fixture.Transport.Batches[1].Should().Equal("nacked", "rejected", "ok");
        fixture.Instrumentation.Received(1).RecordPublishRejected(Arg.Any<string>(), Arg.Any<string>());
        fixture.Instrumentation.Received(1).RecordPublishRejected("key-rejected", "unknown");
    }

    [Fact]
    public async Task PublisherLoop_WhenTheResendThrows_DoesNotSendTheConfirmedMessagesAgain()
    {
        // Arrange — the connection breaks between the nack and the second attempt.
        await using Fixture fixture = new((message, attempt) => (message, attempt) switch
        {
            ("b", 1) => Nacked,
            ("b", 2) => throw new BareWireTransportException("connection lost", "test", endpointAddress: null),
            _ => Confirmed,
        });

        // Act
        await fixture.SendBatchAndStopAsync("a", "b");

        // Assert
        fixture.Transport.Batches.Should().HaveCount(3);
        fixture.Transport.Batches[1].Should().Equal("b");
        fixture.Transport.Batches[2].Should().Equal("b");
        fixture.Instrumentation.DidNotReceive().RecordPublishRejected(Arg.Any<string>(), Arg.Any<string>());
    }

    [Fact]
    public async Task Dispose_WhileWaitingToResend_DrainsFromTheNackedMessageInOrder()
    {
        // Arrange — a delay no test run reaches, so the stop always interrupts the wait.
        await using Fixture fixture = new(
            (message, attempt) => message == "b" && attempt == 1 ? Nacked : Confirmed,
            retryDelay: TimeSpan.FromMinutes(5));
        await fixture.SendAsync("a");
        await fixture.SendAsync("b");
        await fixture.SendAsync("c");
        fixture.Bus.StartPublishing();
        await fixture.Transport.WaitForBatchesAsync(1);
        await fixture.SendAsync("d");

        // Act
        await fixture.Bus.DisposeAsync().AsTask().WaitAsync(Guard, TestContext.Current.CancellationToken);

        // Assert
        fixture.Transport.Batches.Should().HaveCount(2);
        fixture.Transport.Batches[1].Should().Equal("b", "c", "d");
        fixture.Transport.Delivered.Should().Equal("a", "b", "c", "d");
    }

    [Fact]
    public async Task Dispose_WhenTheDrainedMessageIsNacked_LogsAndCountsItWithoutAnotherAttempt()
    {
        // Arrange
        await using Fixture fixture = new(
            (message, _) => message == "b" ? Nacked : Confirmed,
            retryDelay: TimeSpan.FromMinutes(5));
        await fixture.SendAsync("b");
        fixture.Bus.StartPublishing();
        await fixture.Transport.WaitForBatchesAsync(1);

        // Act
        await fixture.Bus.DisposeAsync().AsTask().WaitAsync(Guard, TestContext.Current.CancellationToken);

        // Assert
        fixture.Transport.Batches.Should().HaveCount(2);
        fixture.Log.Entries.Should().ContainSingle(e => e.Level == LogLevel.Error)
            .Which.Message.Should().Contain("'unknown'").And.Contain("'key-b'");
        fixture.Instrumentation.Received(1).RecordPublishRejected("key-b", "unknown");
    }

    [Fact]
    public async Task PublisherLoop_AfterNacksAndRejections_ReleasesEveryPendingMessageOnce()
    {
        // Arrange
        await using Fixture fixture = new((message, attempt) => message switch
        {
            "nacked" when attempt == 1 => Nacked,
            "lost" => Nacked,
            "rejected" => Rejected,
            _ => Confirmed,
        });

        // Act
        await fixture.SendBatchAndStopAsync("ok", "nacked", "lost", "rejected");

        // Assert
        foreach (string name in (string[])["ok", "nacked", "lost", "rejected"])
        {
            fixture.Instrumentation.Received(1).RecordPublishPending($"key-{name}", +1);
            fixture.Instrumentation.Received(1).RecordPublishPending($"key-{name}", -1);
        }
    }

    [Fact]
    public async Task PublisherLoop_WhenAResponseIsRejected_CountsItUnderTheFixedReplyTag()
    {
        // Arrange — the reply queue name comes from the sender of the request, so it must not become a metric tag.
        await using Fixture fixture = new((_, _) => Rejected);
        CancellationToken ct = TestContext.Current.CancellationToken;
        ISendEndpoint endpoint = await fixture.Bus.GetSendEndpoint(new Uri("queue://localhost/amq.gen-1"), ct);

        // Act
        await ((IResponseSendEndpoint)endpoint).SendResponseAsync(new BusTestMessage("r"), ct);
        fixture.Bus.StartPublishing();
        await fixture.Transport.WaitForBatchesAsync(1);
        await fixture.Bus.DisposeAsync();

        // Assert
        fixture.Instrumentation.Received(1).RecordPublishRejected("(reply)", Arg.Any<string>());
    }

    private sealed class Fixture : IAsyncDisposable
    {
        public Fixture(Func<string, int, SendResult> answer, TimeSpan? retryDelay = null)
        {
            Transport = new ScriptedTransport(answer);

            IMessageSerializer serializer = Substitute.For<IMessageSerializer>();
            serializer.ContentType.Returns("application/json");

            Bus = new BareWireBus(
                Transport,
                new DefaultSerializerResolver(serializer),
                new MessagePipeline(
                    new MiddlewareChain([]),
                    Substitute.For<IDeserializerResolver>(),
                    NullLogger<MessagePipeline>.Instance,
                    new NullInstrumentation()),
                new FlowController(NullLogger<FlowController>.Instance),
                new PublishFlowControlOptions(),
                Log,
                Instrumentation,
                publisherRetryInitialDelay: retryDelay ?? TimeSpan.FromMilliseconds(1));
        }

        public BareWireBus Bus { get; }

        public ScriptedTransport Transport { get; }

        public CapturingLogger<BareWireBus> Log { get; } = new();

        public IBareWireInstrumentation Instrumentation { get; } = Substitute.For<IBareWireInstrumentation>();

        // The address supplies the routing key, so every message of a test can be told apart by its name.
        public async Task SendAsync(string name)
        {
            CancellationToken ct = TestContext.Current.CancellationToken;
            ISendEndpoint endpoint = await Bus.GetSendEndpoint(new Uri($"queue://localhost/key-{name}"), ct);
            await endpoint.SendAsync(new BusTestMessage(name), ct);
        }

        // Everything is queued before the loop starts, so it goes out as one batch.
        public async Task SendBatchAndStopAsync(params string[] names)
        {
            foreach (string name in names)
                await SendAsync(name);

            Bus.StartPublishing();
            await Transport.WaitForBatchesAsync(1);
            await WaitUntilIdleAsync();
            await Bus.DisposeAsync();
        }

        private async Task WaitUntilIdleAsync()
        {
            using CancellationTokenSource deadline = new(Guard);
            while (!Bus.IsPublishIdle)
                await Task.Delay(5, deadline.Token);
        }

        public ValueTask DisposeAsync() => Bus.DisposeAsync();
    }

    // Answers per message name (taken from the routing key) and per attempt of that name.
    private sealed class ScriptedTransport(Func<string, int, SendResult> answer)
        : ITransportAdapter, IOrderedRetryTransport
    {
        private readonly Dictionary<string, int> _attempts = [];
        private readonly Lock _gate = new();
        private readonly List<string[]> _batches = [];
        private readonly List<string> _delivered = [];

        // Names in the order the transport confirmed them.
        public string[] Delivered
        {
            get
            {
                lock (_gate)
                    return [.. _delivered];
            }
        }

        // Names the transport tried to send, per call.
        public string[][] Batches
        {
            get
            {
                lock (_gate)
                    return [.. _batches];
            }
        }

        public string TransportName => "test";

        public TransportCapabilities Capabilities => TransportCapabilities.None;

        public Task<IReadOnlyList<SendResult>> SendBatchAsync(
            IReadOnlyList<OutboundMessage> messages, CancellationToken cancellationToken = default)
            => Send(messages, stopAtRefusal: false);

        public Task<IReadOnlyList<SendResult>> SendBatchUntilRefusedAsync(
            IReadOnlyList<OutboundMessage> messages, CancellationToken cancellationToken = default)
            => Send(messages, stopAtRefusal: true);

        private Task<IReadOnlyList<SendResult>> Send(IReadOnlyList<OutboundMessage> messages, bool stopAtRefusal)
        {
            string[] names = [.. messages.Select(m => m.RoutingKey.Replace("key-", "", StringComparison.Ordinal))];
            SendResult[] results = new SendResult[names.Length];
            Array.Fill(results, Nacked);
            int sent = 0;

            lock (_gate)
            {
                try
                {
                    while (sent < names.Length)
                    {
                        string name = names[sent];
                        _attempts[name] = _attempts.GetValueOrDefault(name) + 1;
                        sent++;
                        SendResult result = results[sent - 1] = answer(name, _attempts[name]);

                        if (result.IsConfirmed)
                            _delivered.Add(name);
                        else if (stopAtRefusal && result.IsRetryable)
                            break;
                    }
                }
                finally
                {
                    _batches.Add(names[..sent]);
                }
            }

            return Task.FromResult<IReadOnlyList<SendResult>>(results);
        }

        public async Task WaitForBatchesAsync(int count)
        {
            using CancellationTokenSource deadline = new(Guard);
            while (Batches.Length < count)
                await Task.Delay(5, deadline.Token);
        }

        public async IAsyncEnumerable<InboundMessage> ConsumeAsync(
            string endpointName,
            FlowControlOptions flowControl,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
            yield break;
        }

        public Task SettleAsync(
            SettlementAction action, InboundMessage message, CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public Task DeployTopologyAsync(TopologyDeclaration topology, CancellationToken cancellationToken = default)
            => Task.CompletedTask;
    }
}
