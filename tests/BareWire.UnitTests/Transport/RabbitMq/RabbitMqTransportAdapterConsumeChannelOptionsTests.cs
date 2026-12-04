#pragma warning disable CA2012 // NSubstitute .Returns()/Received on ValueTask is a known false positive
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
/// Characterizes the broker-facing options <see cref="RabbitMqTransportAdapter.ConsumeAsync"/> uses to open the
/// consumer channel (<c>CreateChannelOptions</c>), set the prefetch (<c>basic.qos</c>) and start the consumer
/// (<c>basic.consume</c>).
/// </summary>
public sealed class RabbitMqTransportAdapterConsumeChannelOptionsTests
{
    private const string ConsumerTag = "ctag-1";
    private const string Queue = "consume-options-queue";

    // Bounds the whole test so a regression fails instead of hanging.
    private static readonly TimeSpan TestTimeout = TimeSpan.FromSeconds(5);

    private sealed class Harness
    {
        internal required RabbitMqTransportAdapter Adapter { get; init; }

        internal required IChannel Channel { get; init; }

        internal required IConnection Connection { get; init; }

        internal IAsyncBasicConsumer? Consumer { get; set; }
    }

    private static Harness CreateHarness()
    {
        IChannel channel = Substitute.For<IChannel>();
        channel.IsOpen.Returns(true);
        channel.BasicQosAsync(Arg.Any<uint>(), Arg.Any<ushort>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(Task.CompletedTask);
        channel.BasicCancelAsync(Arg.Any<string>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(Task.CompletedTask);
        channel.BasicNackAsync(Arg.Any<ulong>(), Arg.Any<bool>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(_ => ValueTask.CompletedTask);
        channel.CloseAsync(Arg.Any<CancellationToken>()).Returns(Task.CompletedTask);
        channel.DisposeAsync().Returns(_ => ValueTask.CompletedTask);

        IConnection connection = Substitute.For<IConnection>();
        connection.IsOpen.Returns(true);
        connection.CreateChannelAsync(Arg.Any<CreateChannelOptions?>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(channel));

        var adapter = new RabbitMqTransportAdapter(
            new RabbitMqTransportOptions { ConnectionString = "amqp://guest:guest@localhost:5672/" },
            NullLogger<RabbitMqTransportAdapter>.Instance);

        // EnsureConnectedAsync returns early when _connection is open, so no broker connection is attempted.
        FieldInfo? field = typeof(RabbitMqTransportAdapter)
            .GetField("_connection", BindingFlags.NonPublic | BindingFlags.Instance);
        field.Should().NotBeNull("_connection field must exist on RabbitMqTransportAdapter");
        field!.SetValue(adapter, connection);

        var harness = new Harness { Adapter = adapter, Channel = channel, Connection = connection };

        channel.BasicConsumeAsync(
                Arg.Any<string>(), Arg.Any<bool>(), Arg.Any<string>(), Arg.Any<bool>(), Arg.Any<bool>(),
                Arg.Any<IDictionary<string, object?>?>(), Arg.Any<IAsyncBasicConsumer>(), Arg.Any<CancellationToken>())
            .Returns(callInfo =>
            {
                harness.Consumer = callInfo.ArgAt<IAsyncBasicConsumer>(6);
                return Task.FromResult(ConsumerTag);
            });

        return harness;
    }

    // Starts consuming, waits (bounded) until basic.consume has been issued, runs the assertions and always stops
    // the consumer afterwards without masking an assertion failure.
    private static async Task RunWhileConsumingAsync(
        FlowControlOptions options, Func<Harness, Task> assertAsync)
    {
        Harness harness = CreateHarness();
        using var cts = new CancellationTokenSource(TestTimeout);
        IAsyncEnumerator<InboundMessage> enumerator = harness.Adapter
            .ConsumeAsync(Queue, options, cts.Token)
            .GetAsyncEnumerator(cts.Token);
        ValueTask<bool> pendingMove = enumerator.MoveNextAsync();
        Exception? original = null;
        try
        {
            // Bounded wait: ends when the consumer is captured, when the first move completes (e.g. a setup
            // failure) or, at the latest, when the test timeout cancels the token.
            while (harness.Consumer is null && !pendingMove.IsCompleted)
            {
                cts.Token.ThrowIfCancellationRequested();
                await Task.Delay(1, cts.Token);
            }

            harness.Consumer.Should().NotBeNull("basic.consume must have been issued");

            await assertAsync(harness);
        }
        catch (Exception ex)
        {
            original = ex;
            throw;
        }
        finally
        {
            try
            {
                await StopQuietlyAsync(cts, pendingMove, enumerator);
            }
            catch (Exception) when (original is not null)
            {
                // The test already failed; keep the original failure instead of the teardown one.
            }
        }
    }

    private static async Task StopQuietlyAsync(
        CancellationTokenSource cts, ValueTask<bool> pendingMove, IAsyncEnumerator<InboundMessage> enumerator)
    {
        await cts.CancelAsync();
        try
        {
            await pendingMove;
        }
        catch (OperationCanceledException)
        {
            // Expected: the token is honoured before every read.
        }

        await enumerator.DisposeAsync();
    }

    [Fact]
    public async Task ConsumeAsync_CreatesConsumerChannelWithConfirmsDisabledAndSingleDispatch()
    {
        // Arrange / Act / Assert
        await RunWhileConsumingAsync(new FlowControlOptions(), async harness =>
        {
            await harness.Connection.Received(1).CreateChannelAsync(
                Arg.Is<CreateChannelOptions?>(o =>
                    o != null
                    && !o.PublisherConfirmationsEnabled
                    && !o.PublisherConfirmationTrackingEnabled
                    && o.ConsumerDispatchConcurrency == 1),
                Arg.Any<CancellationToken>());
        });
    }

    [Theory]
    [InlineData(1)]
    [InlineData(100)]
    [InlineData(1500)]
    public async Task ConsumeAsync_SetsPerConsumerQosFromMaxInFlightMessages(int maxInFlight)
    {
        // Arrange / Act / Assert
        await RunWhileConsumingAsync(
            new FlowControlOptions { MaxInFlightMessages = maxInFlight },
            async harness =>
            {
                await harness.Channel.Received(1).BasicQosAsync(
                    Arg.Is(0u), Arg.Is((ushort)maxInFlight), Arg.Is(false), Arg.Any<CancellationToken>());
            });
    }

    [Fact]
    public async Task ConsumeAsync_MaxInFlightAboveUshortMax_ClampsPrefetchToUshortMax()
    {
        // Arrange / Act / Assert
        await RunWhileConsumingAsync(
            new FlowControlOptions { MaxInFlightMessages = ushort.MaxValue + 10 },
            async harness =>
            {
                await harness.Channel.Received(1).BasicQosAsync(
                    Arg.Is(0u), Arg.Is(ushort.MaxValue), Arg.Is(false), Arg.Any<CancellationToken>());
            });
    }

    [Fact]
    public async Task ConsumeAsync_StartsManualAckNonExclusiveConsumerOnEndpointQueue()
    {
        // Arrange / Act / Assert
        await RunWhileConsumingAsync(new FlowControlOptions(), async harness =>
        {
            await harness.Channel.Received(1).BasicConsumeAsync(
                Arg.Is(Queue),
                Arg.Is(false),
                Arg.Is(string.Empty),
                Arg.Is(false),
                Arg.Is(false),
                Arg.Is<IDictionary<string, object?>?>(a => a == null),
                Arg.Any<IAsyncBasicConsumer>(),
                Arg.Any<CancellationToken>());
        });
    }

    [Fact]
    public async Task ConsumeAsync_WhenStarting_SetsQosBeforeConsume()
    {
        // Arrange / Act / Assert
        await RunWhileConsumingAsync(new FlowControlOptions(), harness =>
        {
            Received.InOrder(() =>
            {
                _ = harness.Channel.BasicQosAsync(
                    Arg.Any<uint>(), Arg.Any<ushort>(), Arg.Any<bool>(), Arg.Any<CancellationToken>());
                _ = harness.Channel.BasicConsumeAsync(
                    Arg.Any<string>(), Arg.Any<bool>(), Arg.Any<string>(), Arg.Any<bool>(), Arg.Any<bool>(),
                    Arg.Any<IDictionary<string, object?>?>(), Arg.Any<IAsyncBasicConsumer>(),
                    Arg.Any<CancellationToken>());
            });
            return Task.CompletedTask;
        });
    }
}
