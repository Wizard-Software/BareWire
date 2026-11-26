using BareWire.Abstractions.Transport;
using BareWire.Transport.RabbitMQ.Internal;
using Microsoft.Extensions.Logging;
using RabbitMQ.Client;

namespace BareWire.Transport.RabbitMQ;

internal sealed partial class RabbitMqTransportAdapter
{
    /// <inheritdoc cref="IDurableParkSettlement.ParkHeadDurablyAsync"/>
    public async Task<DurableSettlementResult> ParkHeadDurablyAsync(
        InboundMessage message,
        string deadLetterExchange,
        string deadLetterRoutingKey,
        CancellationToken cancellationToken = default)
    {
        // Resolve the consumer channel BEFORE creating the confirm channel.
        // If the channel cannot be found the head stays unacknowledged.
        IChannel? consumerChannel = ResolveChannelForMessage(message);
        if (consumerChannel is null)
        {
            return new DurableSettlementResult(false, "consumer channel not found");
        }

        // Create an ephemeral publisher-confirm-enabled channel for the re-publication.
        // Confirmations AND tracking are both required: the publish core relies on the client
        // correlating broker nacks and basic.return responses (mandatory=true, no bound queue)
        // with the publish and reporting them as failures.
        IChannel confirmChannel;
        try
        {
            var channelOptions = new CreateChannelOptions(
                publisherConfirmationsEnabled: true,
                publisherConfirmationTrackingEnabled: true);

            confirmChannel = await _connection!
                .CreateChannelAsync(channelOptions, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Channel-max exhausted or connection-level failure — failed-settle, not crash.
            return new DurableSettlementResult(false, "channel unavailable");
        }

        ConfirmedPublishOutcome outcome;
        try
        {
            (BasicProperties props, Dictionary<string, object?> amqpHeaders) =
                _headerMapper.MapOutbound(message.Headers);

            if (amqpHeaders.Count > 0)
            {
                props.Headers = amqpHeaders;
            }

            // Flatten ReadOnlySequence<byte> → ReadOnlyMemory<byte>.
            // Single-segment fast-path is zero-copy; multi-segment allocates (park is not hot-path).
            ReadOnlyMemory<byte> body = FlattenBody(message.Body);

            // The park has no confirm timeout: no timeout token is passed.
            // The core publishes mandatory so an unroutable dead-letter exchange is reported as a
            // return instead of a false durable-ack that would break the durable-park invariant.
            outcome = await ConfirmedPublisher.PublishAsync(
                confirmChannel,
                deadLetterExchange,
                deadLetterRoutingKey,
                props,
                body,
                confirmTimeoutToken: default,
                cancellationToken).ConfigureAwait(false);

            // Logged here, before the confirm channel is closed, exactly as before the refactor.
            // SEC-2: log only the exchange name (config constant), never body/headers.
            if (outcome == ConfirmedPublishOutcome.Returned)
            {
                LogDurableParkMessageReturned(deadLetterExchange);
            }
            else if (outcome != ConfirmedPublishOutcome.Confirmed)
            {
                LogDurableParkNack(deadLetterExchange);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Header mapping or body flattening failed.
            LogDurableParkNack(deadLetterExchange);
            return new DurableSettlementResult(false, "publish nack");
        }
        finally
        {
            try
            {
                await confirmChannel.CloseAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                LogPublishChannelCloseError(ex);
            }

            await confirmChannel.DisposeAsync().ConfigureAwait(false);
        }

        switch (outcome)
        {
            case ConfirmedPublishOutcome.Confirmed:
                // Re-publication was durably confirmed by the broker.
                // ACK the original delivery ONLY now — the durable-park invariant:
                // the ordering key must not be released before the head is durably parked.
                await consumerChannel.BasicAckAsync(
                    deliveryTag: message.DeliveryTag,
                    multiple: false,
                    cancellationToken: cancellationToken).ConfigureAwait(false);

                return new DurableSettlementResult(true, null);

            case ConfirmedPublishOutcome.Returned:
                // Dead-letter exchange has no bound queue.
                return new DurableSettlementResult(false, "message returned unrouted");

            default:
                // Nacked, TimedOut, ChannelClosed, Ambiguous: not durably stored (or unknown) — keep the head.
                return new DurableSettlementResult(false, "publish nack");
        }
    }

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "Durable park publish nack from broker for dead-letter exchange '{DeadLetterExchange}'.")]
    private partial void LogDurableParkNack(string deadLetterExchange);

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "Durable park message returned unrouted from dead-letter exchange '{DeadLetterExchange}'. " +
                  "No queue is bound to the exchange — settlement not confirmed.")]
    private partial void LogDurableParkMessageReturned(string deadLetterExchange);

    /// <summary>
    /// Flattens a <see cref="System.Buffers.ReadOnlySequence{T}"/> of bytes into a
    /// <see cref="ReadOnlyMemory{T}"/>.
    /// Single-segment sequences are returned zero-copy via <c>First</c>;
    /// multi-segment sequences are copied into a new array (park is not a hot-path).
    /// </summary>
    private static ReadOnlyMemory<byte> FlattenBody(System.Buffers.ReadOnlySequence<byte> sequence)
    {
        if (sequence.IsSingleSegment)
        {
            return sequence.First;
        }

        // Multi-segment: copy into a contiguous array. Allocation is acceptable for park (non-hot-path).
        byte[] buffer = new byte[sequence.Length];
        int offset = 0;
        foreach (ReadOnlyMemory<byte> segment in sequence)
        {
            segment.Span.CopyTo(buffer.AsSpan(offset));
            offset += segment.Length;
        }

        return buffer;
    }
}
