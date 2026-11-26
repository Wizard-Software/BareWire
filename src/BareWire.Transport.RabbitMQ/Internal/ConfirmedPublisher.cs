using RabbitMQ.Client;
using RabbitMQ.Client.Exceptions;

namespace BareWire.Transport.RabbitMQ.Internal;

/// <summary>Broker outcome of a confirmed, mandatory publish.</summary>
internal enum ConfirmedPublishOutcome
{
    // The zero value is a failure on purpose: an unset outcome must never read as a confirm.
    Ambiguous = 0,
    Confirmed,
    Returned,
    Nacked,
    TimedOut,
    ChannelClosed,
}

internal static class ConfirmedPublisher
{
    /// <summary>
    /// Publishes with mandatory:true and classifies the broker outcome. Never creates, closes or
    /// disposes the channel, never creates a token source, never settles any delivery.
    /// </summary>
    /// <param name="confirmChannel">A channel with publisher confirmations and tracking enabled.</param>
    /// <param name="exchange">The target exchange; an empty string is the AMQP default exchange.</param>
    /// <param name="routingKey">The routing key.</param>
    /// <param name="properties">The AMQP basic properties of the message.</param>
    /// <param name="body">The message body.</param>
    /// <param name="confirmTimeoutToken">
    /// A caller-owned token that bounds the wait for the broker confirm; <c>default</c> means no timeout.
    /// </param>
    /// <param name="cancellationToken">The stop token; its cancellation always propagates.</param>
    /// <returns>The classified broker outcome.</returns>
    /// <remarks>
    /// Hard precondition: <paramref name="confirmChannel"/> was created with both
    /// publisherConfirmationsEnabled and publisherConfirmationTrackingEnabled set to true. On a
    /// channel without confirms the publish completes after the frame is written and this method
    /// reports Confirmed although the broker confirmed nothing.
    /// When <paramref name="confirmTimeoutToken"/> can be cancelled it is the token handed to the
    /// publish, so the caller must make it observe <paramref name="cancellationToken"/> as well
    /// (for example a caller-owned source linked once to the stop token and reused).
    /// TimedOut, ChannelClosed and Ambiguous mean the outcome is unknown: the broker may already
    /// hold a copy, so a caller must treat them as a possible duplicate, never as "not published".
    /// </remarks>
    internal static async Task<ConfirmedPublishOutcome> PublishAsync(
        IChannel confirmChannel,
        string exchange,
        string routingKey,
        BasicProperties properties,
        ReadOnlyMemory<byte> body,
        CancellationToken confirmTimeoutToken,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(confirmChannel);
        ArgumentNullException.ThrowIfNull(exchange);
        ArgumentNullException.ThrowIfNull(routingKey);
        ArgumentNullException.ThrowIfNull(properties);

        CancellationToken publishToken = confirmTimeoutToken.CanBeCanceled ? confirmTimeoutToken : cancellationToken;

        try
        {
            // mandatory:true makes the broker return the message when no queue is bound, which the client
            // surfaces as a return-flavoured publish failure instead of a silent drop.
            await confirmChannel.BasicPublishAsync<BasicProperties>(
                exchange: exchange,
                routingKey: routingKey,
                mandatory: true,
                basicProperties: properties,
                body: body,
                cancellationToken: publishToken).ConfigureAwait(false);

            return ConfirmedPublishOutcome.Confirmed;
        }
        catch (PublishException ex) when (ex.IsReturn)
        {
            return ConfirmedPublishOutcome.Returned;
        }
        catch (PublishException)
        {
            return ConfirmedPublishOutcome.Nacked;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested
                                                 && confirmTimeoutToken.IsCancellationRequested)
        {
            return ConfirmedPublishOutcome.TimedOut;
        }
        catch (Exception ex) when (ex is AlreadyClosedException or OperationInterruptedException)
        {
            return ConfirmedPublishOutcome.ChannelClosed;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Unknown failure: the broker may or may not hold a copy.
            return ConfirmedPublishOutcome.Ambiguous;
        }
    }
}
