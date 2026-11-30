using System.Buffers;
using System.Text;
using BareWire.Abstractions.Exceptions;
using BareWire.Abstractions.Transport;
using BareWire.Transport.RabbitMQ.Internal;
using BareWire.Transport.RabbitMQ.Topology;
using Microsoft.Extensions.Logging;
using RabbitMQ.Client;

namespace BareWire.Transport.RabbitMQ;

internal sealed partial class RabbitMqTransportAdapter
{
    // Consecutive confirm timeouts on one channel before it is replaced. Internal on purpose: not a public option.
    internal const int ConsecutiveTimeoutsBeforeReplace = 3;

    // The longest value of a short AMQP string (a property or a header key): 255 bytes of UTF-8.
    private const int MaxShortStringBytes = 255;

    private readonly DelayedRedeliveryChannelSet _delayedRedeliveryChannels;
    private readonly TimeoutCancellationPool _timeoutPool;

    /// <summary>
    /// Gets the longest delay a delayed copy can carry: the broker limit of <c>x-message-ttl</c>.
    /// </summary>
    public TimeSpan MaxDelay { get; } =
        TimeSpan.FromMilliseconds(DelayedRedeliveryTopology.MaxMessageTtlMilliseconds);

    // Creates the confirm channel of an endpoint. A seam for tests; the default opens it on the publish connection.
    // Assigned in the constructor and reached through an intermediate delegate, so a test may replace it later.
    internal Func<CancellationToken, Task<IChannel>> CreateDelayedRedeliveryChannel { get; set; }

    // Confirmations and tracking are both required for the outcome mapping. The outstanding-confirmation limiter is
    // left out on purpose: the client's default would delay publishes above roughly 64 unconfirmed ones, and the
    // number of unconfirmed copies is already bounded by the endpoint's concurrent message limit.
    internal static CreateChannelOptions DelayedRedeliveryChannelOptions() =>
        new(
            publisherConfirmationsEnabled: true,
            publisherConfirmationTrackingEnabled: true,
            outstandingPublisherConfirmationsRateLimiter: null);

    private async Task<IChannel> CreateDefaultDelayedRedeliveryChannelAsync(CancellationToken cancellationToken)
    {
        IConnection publishConnection = await EnsurePublishConnectedAsync(boundOpen: true, cancellationToken)
            .ConfigureAwait(false);

        return await publishConnection
            .CreateChannelAsync(DelayedRedeliveryChannelOptions(), cancellationToken)
            .ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask RedeliverAsync(
        InboundMessage message,
        int level,
        TimeSpan delay,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(message);
        ArgumentOutOfRangeException.ThrowIfLessThan(level, 1);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(delay, TimeSpan.Zero);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(delay, MaxDelay);
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        cancellationToken.ThrowIfCancellationRequested();

        // An unknown consumer is an adapter state problem, not a verdict on the message: ambiguous, so the core
        // requeues the original.
        string endpointQueue = ResolveEndpointQueue(message)
            ?? throw new InvalidOperationException(
                "The consumer of the message to redeliver is not registered with the RabbitMQ adapter.");

        // The native strategy republishes to the endpoint queue itself, so there is no level queue: neither the
        // whole-second rule nor the level queue name limit applies to it.
        bool native = UsesNativeDeliveryTime(endpointQueue);
        string routingKey;
        if (native)
        {
            routingKey = endpointQueue;
        }
        else
        {
            // A level queue exists only for whole seconds, and its name must fit the broker limit. Both are final
            // answers: a requeue would repeat them for ever, so the message is dead-lettered.
            if (delay.Ticks % TimeSpan.TicksPerSecond != 0)
            {
                throw Reject(message, endpointQueue, level, "delay_not_whole_seconds");
            }

            routingKey = DelayedRedeliveryQueueName.Format(endpointQueue, delay);
            if (Encoding.UTF8.GetByteCount(routingKey) > DelayedRedeliveryQueueName.MaxQueueNameBytes)
            {
                throw Reject(message, endpointQueue, level, "queue_name_too_long");
            }
        }

        (Dictionary<string, string> copyHeaders, int deferrals) =
            DelayedRedeliveryCopyHeaders.Build(message.Headers, level);
        (BasicProperties props, Dictionary<string, object?> amqpHeaders) =
            _headerMapper.MapOutboundForDelayedRedelivery(copyHeaders, level, deferrals);
        props.Headers = amqpHeaders;

        if (native)
        {
            // Assigned through the indexer, never TryAdd, and after the header mapping: the computed time must win
            // over any value a mapping could bring. Before the size checks so they count this header.
            amqpHeaders[NativeDeliveryTime.HeaderName] =
                NativeDeliveryTime.ComputeDueUnixMilliseconds(_timeProvider.GetUtcNow(), delay);
        }

        // The client throws for a short string above 255 bytes, which would read as an ambiguous failure, replace a
        // healthy channel and requeue for ever. Checked before a channel is touched.
        if (HasOverlongShortString(props, amqpHeaders))
        {
            throw Reject(message, endpointQueue, level, "property_too_long");
        }

        // The copy carries every header of the original, and a decoded header can grow (invalid UTF-8 becomes
        // U+FFFD, three bytes each), so a header frame that fitted the original may not fit the copy. An oversized
        // content header would end as an ambiguous failure that is requeued for ever and costs a channel each time.
        if (DelayedRedeliveryHeaderSize.ExceedsFrameMax(props, amqpHeaders, ResolvePublishFrameMax()))
        {
            throw Reject(message, endpointQueue, level, "headers_too_large");
        }

        byte[]? rented = null;
        CancellationTokenSource timeout = _timeoutPool.Rent(_options.DelayedRedeliveryConfirmTimeout);
        CancellationTokenRegistration registration = default;
        try
        {
            registration = cancellationToken.UnsafeRegister(
                static state => ((CancellationTokenSource)state!).Cancel(), timeout);

            ReadOnlyMemory<byte> body = FlattenBodyPooled(message.Body, ref rented);

            await PublishDelayedCopyAsync(message, endpointQueue, routingKey, level, props, body, timeout, cancellationToken)
                .ConfigureAwait(false);
        }
        finally
        {
            // The registration goes first: Dispose waits for a callback in flight, so a late cancellation of the
            // caller cannot reach the source after it is rented by somebody else.
            registration.Dispose();
            _timeoutPool.Return(timeout);

            if (rented is not null)
            {
                ArrayPool<byte>.Shared.Return(rented);
            }
        }
    }

    // Linear scan by index: one declaration per endpoint with delayed redelivery. A for loop over the list avoids the
    // boxed enumerator a foreach over IReadOnlyList<T> would allocate on every redelivery.
    // No declaration (an adapter used outside the bus) keeps the cascade behaviour.
    private bool UsesNativeDeliveryTime(string endpointQueue)
    {
        IReadOnlyList<DelayedRedeliveryDeclaration> declarations = _options.DelayedRedeliveryDeclarations;
        for (int i = 0; i < declarations.Count; i++)
        {
            DelayedRedeliveryDeclaration declaration = declarations[i];
            if (string.Equals(declaration.EndpointQueue, endpointQueue, StringComparison.Ordinal))
            {
#pragma warning disable BWEXP0043 // the transport itself implements the experimental strategy
                return declaration.Strategy == RabbitMqDelayedRedeliveryStrategy.NativeDeliveryTime;
#pragma warning restore BWEXP0043
            }
        }

        return false;
    }

    private async Task PublishDelayedCopyAsync(
        InboundMessage message,
        string endpointQueue,
        string routingKey,
        int level,
        BasicProperties props,
        ReadOnlyMemory<byte> body,
        CancellationTokenSource timeout,
        CancellationToken cancellationToken)
    {
        ChannelLease lease;
        try
        {
            lease = await _delayedRedeliveryChannels.GetOrCreateAsync(endpointQueue, timeout.Token)
                .ConfigureAwait(false);

            // A timeout that elapsed while the channel was acquired is not a confirm timeout: nothing was published
            // and the channel is not at fault.
            timeout.Token.ThrowIfCancellationRequested();
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            LogOutcome(message, endpointQueue, level, "channel_acquire_timeout");
            throw timeout.IsCancellationRequested
                ? new TimeoutException(
                    $"Acquiring the delayed redelivery channel for endpoint '{endpointQueue}' did not complete " +
                    "within DelayedRedeliveryConfirmTimeout.",
                    ex)
                : new BareWireTransportException(
                    $"Acquiring the delayed redelivery channel for endpoint '{endpointQueue}' was cancelled.",
                    TransportName,
                    endpointAddress: null,
                    innerException: ex);
        }

        ConfirmedPublishOutcome outcome = await ConfirmedPublisher.PublishAsync(
                lease.Channel,
                exchange: string.Empty,
                routingKey: routingKey,
                props,
                body,
                confirmTimeoutToken: timeout.Token,
                cancellationToken).ConfigureAwait(false);

        switch (outcome)
        {
            case ConfirmedPublishOutcome.Confirmed:
                _delayedRedeliveryChannels.RecordBrokerResponse(lease);
                return;

            case ConfirmedPublishOutcome.Returned:
                _delayedRedeliveryChannels.RecordBrokerResponse(lease);
                throw Reject(message, endpointQueue, level, "returned");

            case ConfirmedPublishOutcome.Nacked:
                _delayedRedeliveryChannels.RecordBrokerResponse(lease);
                throw Reject(message, endpointQueue, level, "confirm_nack");

            case ConfirmedPublishOutcome.TimedOut:
                bool replaced = _delayedRedeliveryChannels.RecordTimeout(lease);
                LogOutcome(message, endpointQueue, level, replaced ? "confirm_timeout_channel_replaced" : "confirm_timeout");
                throw new TimeoutException(
                    $"The broker did not confirm the delayed copy for endpoint '{endpointQueue}' within " +
                    "DelayedRedeliveryConfirmTimeout.");

            default:
                // ChannelClosed or Ambiguous: the copy may exist; the channel is not trusted any more.
                _delayedRedeliveryChannels.Invalidate(lease);
                LogOutcome(message, endpointQueue, level, outcome.ToString());
                throw new BareWireTransportException(
                    $"The delayed copy for endpoint '{endpointQueue}' ended with an unknown outcome ({outcome}).",
                    TransportName,
                    endpointAddress: null);
        }
    }

    // The frame_max negotiated by the open publish connection (0 = unlimited). Reading it must not open a
    // connection, so before the first one is open the broker default stands in; the next copy sees the real value.
    private uint ResolvePublishFrameMax() =>
        Volatile.Read(ref _publishConnection) is { IsOpen: true } connection
            ? connection.FrameMax
            : DelayedRedeliveryHeaderSize.DefaultFrameMax;

    private DelayedRedeliveryRejectedException Reject(
        InboundMessage message, string endpointQueue, int level, string reason)
    {
        LogOutcome(message, endpointQueue, level, reason);
        return new DelayedRedeliveryRejectedException(endpointQueue, level, reason);
    }

    private string? ResolveEndpointQueue(InboundMessage message)
    {
        if (message.Headers.TryGetValue(ChannelIdHeaderName, out string? channelId) &&
            !string.IsNullOrEmpty(channelId) &&
            _activeConsumers.TryGetValue(channelId, out RabbitMqConsumer? consumer) &&
            !string.IsNullOrEmpty(consumer.EndpointName))
        {
            return consumer.EndpointName;
        }

        return null;
    }

    // Single-segment bodies are published zero-copy; a multi-segment body is copied into a pooled array that the
    // caller returns after the publish.
    private static ReadOnlyMemory<byte> FlattenBodyPooled(ReadOnlySequence<byte> sequence, ref byte[]? rented)
    {
        if (sequence.IsSingleSegment)
        {
            return sequence.First;
        }

        int length = checked((int)sequence.Length);
        rented = ArrayPool<byte>.Shared.Rent(length);
        sequence.CopyTo(rented);
        return rented.AsMemory(0, length);
    }

    private static bool HasOverlongShortString(BasicProperties props, Dictionary<string, object?> amqpHeaders)
    {
        if (IsOverlong(props.MessageId) ||
            IsOverlong(props.CorrelationId) ||
            IsOverlong(props.ContentType) ||
            IsOverlong(props.Type) ||
            IsOverlong(props.ReplyTo))
        {
            return true;
        }

        foreach (string key in amqpHeaders.Keys)
        {
            if (IsOverlong(key))
            {
                return true;
            }
        }

        return false;
    }

    // UTF-8 needs at least one byte per UTF-16 char, so only a string between 86 and 255 chars needs counting.
    private static bool IsOverlong(string? value) =>
        value is not null &&
        (value.Length > MaxShortStringBytes ||
         (value.Length > MaxShortStringBytes / 3 && Encoding.UTF8.GetByteCount(value) > MaxShortStringBytes));

    // The message identifier is logged only when it parses as a Guid: a value taken from a header is outside the
    // control of BareWire and must not reach the log.
    private static string SafeMessageId(InboundMessage message) =>
        Guid.TryParse(message.MessageId, out Guid id) ? id.ToString() : string.Empty;

    // The close of a channel detached from the set: outside every lock, bounded by ShutdownStepTimeout on the
    // adapter's clock and tracked, so DisposeAsync of the adapter waits for it. Never throws.
    private Task CloseDetachedDelayedRedeliveryChannel(IChannel channel) =>
        TrackedClose(CloseDetachedDelayedRedeliveryChannelAsync(channel));

    private Task TrackedClose(Task closeTask)
    {
        TrackPendingClose(closeTask);
        return closeTask;
    }

    private async Task CloseDetachedDelayedRedeliveryChannelAsync(IChannel channel)
    {
        // Yields the lock-holder's thread: the work below runs as a tracked background close.
        await Task.Yield();

        try
        {
            if (channel.IsOpen)
            {
                using var budget = new CancellationTokenSource(ShutdownStepTimeout, _timeProvider);
                await WaitBoundedAsync(channel.CloseAsync(budget.Token), budget.Token).ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            LogChannelCloseFailed(ex);
        }

        try
        {
            await DisposeBoundedAsync(channel.DisposeAsync()).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            LogChannelCloseFailed(ex);
        }
    }

    // Type only: the text of a close failure can carry broker details.
    private void LogChannelCloseFailed(Exception ex)
    {
        if (_logger.IsEnabled(LogLevel.Debug))
        {
            string exceptionType = ex.GetType().Name;
            LogDelayedRedeliveryChannelCloseFailed(exceptionType);
        }
    }

    // The identifier is parsed only when the entry is written.
    private void LogOutcome(InboundMessage message, string endpointQueue, int level, string outcome)
    {
        if (_logger.IsEnabled(LogLevel.Warning))
        {
            LogDelayedRedeliveryOutcome(endpointQueue, level, outcome, SafeMessageId(message));
        }
    }

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "Delayed redelivery on endpoint '{EndpointName}' to level {Level} ended with '{Outcome}' " +
                  "(message '{MessageId}').")]
    private partial void LogDelayedRedeliveryOutcome(string endpointName, int level, string outcome, string messageId);

    [LoggerMessage(Level = LogLevel.Debug,
        Message = "Closing a detached delayed redelivery channel failed ({ExceptionType}).")]
    private partial void LogDelayedRedeliveryChannelCloseFailed(string exceptionType);
}
