using BareWire.Abstractions;
using BareWire.Abstractions.Exceptions;
using BareWire.Abstractions.Pipeline;
using BareWire.Abstractions.Transport;
using BareWire.Pipeline;
using Microsoft.Extensions.Logging;

namespace BareWire.DelayedRedelivery;

/// <summary>
/// Settlement stage of delayed redelivery (second-level retry). The runner invokes it after the pipeline has failed
/// and its dependency-injection scope (and any outbox transaction) is already gone, so it sees the final failure
/// of the whole pipeline. It decides between republishing the message to the next level through
/// <see cref="IDelayedRedeliveryTransport"/> and dead-lettering it, and maps the republish result onto the
/// settlement of the original. One instance per runner; the only state is the saturating backoff streak.
/// </summary>
/// <remarks>
/// The stage is total: <see cref="SettleFailureAsync"/> never throws for a failure of its own and always returns a
/// <see cref="SettlementAction"/>. Every log it writes carries the endpoint name, the message identifier as a
/// <see cref="Guid"/> and the correlation identifier as a <see cref="Guid"/>?, never a raw header value, a payload
/// or exception text.
/// </remarks>
internal sealed partial class DelayedRedeliveryStage
{
    /// <summary>Maximum number of deferrals (Inbox claim still active) per level before the message is dead-lettered.</summary>
    internal const int MaxDeferralsPerLevel = 10;

    /// <summary>The backoff exponent saturates here (2^5 s, capped to <see cref="MaxBackoff"/>).</summary>
    internal const int MaxBackoffExponent = 5;

    /// <summary>The longest backoff before a requeue after an ambiguous outcome.</summary>
    internal static readonly TimeSpan MaxBackoff = TimeSpan.FromSeconds(30);

    private const string CorrelationIdHeader = "correlation-id";

    private readonly IDelayedRedeliveryTransport _transport;
    private readonly string _endpointName;
    private readonly Func<MessageContext, Exception, Task> _onDeadLetter;
    private readonly ILogger _logger;
    private readonly TimeProvider _timeProvider;

    // Consecutive ambiguous outcomes, saturating at MaxBackoffExponent; shared by all lanes of the endpoint.
    private int _ambiguousStreak;

    internal DelayedRedeliveryStage(
        DelayedRedeliveryPolicy policy,
        IDelayedRedeliveryTransport transport,
        string endpointName,
        Func<MessageContext, Exception, Task> onDeadLetter,
        ILogger logger,
        TimeProvider timeProvider)
    {
        Policy = policy ?? throw new ArgumentNullException(nameof(policy));
        _transport = transport ?? throw new ArgumentNullException(nameof(transport));
        _endpointName = endpointName ?? throw new ArgumentNullException(nameof(endpointName));
        _onDeadLetter = onDeadLetter ?? throw new ArgumentNullException(nameof(onDeadLetter));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
    }

    /// <summary>Gets the policy this stage applies (the same instance the runner was given).</summary>
    internal DelayedRedeliveryPolicy Policy { get; }

    /// <summary>Gets the current number of consecutive ambiguous outcomes (0 to <see cref="MaxBackoffExponent"/>).</summary>
    internal int AmbiguousStreak => Volatile.Read(ref _ambiguousStreak);

    /// <summary>Reads the delayed redelivery counter header, clamped to the number of levels. Never throws.</summary>
    /// <param name="headers">The inbound message headers.</param>
    /// <returns>The number of delayed redeliveries performed so far.</returns>
    internal int ReadLevelCount(IReadOnlyDictionary<string, string> headers)
    {
        ArgumentNullException.ThrowIfNull(headers);

        return Policy.ReadCount(headers.TryGetValue(DelayedRedeliveryHeaders.Count, out string? value) ? value : null);
    }

    /// <summary>
    /// Whether a delivery with the given counter runs a single in-process attempt: the full in-process retry
    /// sequence runs on the first delivery only, unless the policy asks for it on every cycle.
    /// </summary>
    /// <param name="levelCount">The value from <see cref="ReadLevelCount"/>.</param>
    /// <returns><see langword="true"/> when in-process retries must be skipped.</returns>
    internal bool UsesSingleAttempt(int levelCount) => !Policy.FullRetryEachCycle && levelCount > 0;

    /// <summary>The wait before requeuing after the <paramref name="k"/>-th consecutive ambiguous outcome: min(2^k s, 30 s), k clamped to [1, 5].</summary>
    /// <param name="k">The consecutive ambiguous outcome number.</param>
    /// <returns>The backoff.</returns>
    internal static TimeSpan BackoffFor(int k)
    {
        int exponent = Math.Clamp(k, 1, MaxBackoffExponent);
        TimeSpan backoff = TimeSpan.FromSeconds(1 << exponent);
        return backoff > MaxBackoff ? MaxBackoff : backoff;
    }

    /// <summary>
    /// Settles a message whose processing failed. Never throws for a failure of its own: an unexpected failure or an
    /// ambiguous republish outcome ends in a backoff and <see cref="SettlementAction.Requeue"/>, and a cancellation
    /// by <paramref name="stopToken"/> ends in an immediate <see cref="SettlementAction.Requeue"/>.
    /// </summary>
    /// <param name="message">The failed inbound message (borrowed; the caller releases it).</param>
    /// <param name="context">The consume context, or <see langword="null"/> when it was never built.</param>
    /// <param name="exception">The failure that left the pipeline.</param>
    /// <param name="isPoison">Whether the ordered-path poison contract would park this message on a Nack.</param>
    /// <param name="stopToken">The runner's stop token.</param>
    /// <returns>The settlement of the original message.</returns>
    internal async ValueTask<SettlementAction> SettleFailureAsync(
        InboundMessage message,
        MessageContext? context,
        Exception exception,
        bool isPoison,
        CancellationToken stopToken)
    {
        ArgumentNullException.ThrowIfNull(message);
        ArgumentNullException.ThrowIfNull(exception);

        try
        {
            return await DecideAsync(message, context, exception, isPoison, stopToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (stopToken.IsCancellationRequested)
        {
            return SettlementAction.Requeue;
        }
        catch (Exception ex)
        {
            // Explicit handling, not a swallow: the stage failed in an unforeseen place, so the state of the
            // original is unknown. Back off and requeue; the message stays in flight and nothing is lost.
            LogStageFailed(_logger, _endpointName, ResolveMessageId(message, context), ResolveCorrelationId(message, context), ex.GetType().Name);
            return await BackoffThenRequeueAsync(stopToken).ConfigureAwait(false);
        }
    }

    private async ValueTask<SettlementAction> DecideAsync(
        InboundMessage message,
        MessageContext? context,
        Exception exception,
        bool isPoison,
        CancellationToken stopToken)
    {
        // 1. Shutdown cancellation: the original stays in flight, the policy is not asked.
        if (exception is OperationCanceledException && stopToken.IsCancellationRequested)
        {
            return SettlementAction.Requeue;
        }

        // 2. An active Inbox claim is not a consumer failure: defer to the current level, before filters and poison.
        if (exception is InboxClaimActiveException)
        {
            return await DeferAsync(message, context, exception, stopToken).ConfigureAwait(false);
        }

        // 3. Poison parking belongs to the poison contract (and its logs).
        if (isPoison)
        {
            return SettlementAction.Nack;
        }

        // 4. Policy filters (also exclude deserialization failures, wrapped or not).
        if (!Policy.ShouldRedeliver(exception))
        {
            return await DeadLetterAsync(message, context, exception, SettlementAction.Nack, stopToken).ConfigureAwait(false);
        }

        // 5. Next level, or exhausted.
        int count = ReadLevelCount(message.Headers);
        if (!Policy.TryGetNextLevel(count, out int level, out TimeSpan delay))
        {
            return await DeadLetterAsync(message, context, exception, SettlementAction.Nack, stopToken).ConfigureAwait(false);
        }

        // 6. Republish protocol.
        return await RedeliverAsync(message, context, exception, level, delay, stopToken).ConfigureAwait(false);
    }

    private async ValueTask<SettlementAction> DeferAsync(
        InboundMessage message,
        MessageContext? context,
        Exception exception,
        CancellationToken stopToken)
    {
        int count = ReadLevelCount(message.Headers);
        int currentLevel = Math.Max(count, 1);
        int deferrals = DelayedRedeliveryCounter.Read(
            message.Headers.TryGetValue(DelayedRedeliveryHeaders.Deferrals, out string? raw) ? raw : null,
            MaxDeferralsPerLevel);

        if (deferrals >= MaxDeferralsPerLevel)
        {
            LogDeferralsExhausted(
                _logger, _endpointName, ResolveMessageId(message, context), ResolveCorrelationId(message, context), currentLevel);
            return await DeadLetterAsync(message, context, exception, SettlementAction.Nack, stopToken).ConfigureAwait(false);
        }

        if (!Policy.TryGetNextLevel(currentLevel - 1, out int level, out TimeSpan delay))
        {
            return await DeadLetterAsync(message, context, exception, SettlementAction.Nack, stopToken).ConfigureAwait(false);
        }

        return await RedeliverAsync(message, context, exception, level, delay, stopToken).ConfigureAwait(false);
    }

    private async ValueTask<SettlementAction> RedeliverAsync(
        InboundMessage message,
        MessageContext? context,
        Exception exception,
        int level,
        TimeSpan delay,
        CancellationToken stopToken)
    {
        try
        {
            await _transport.RedeliverAsync(message, level, delay, stopToken).ConfigureAwait(false);

            // Conditional reset: avoids a write to a cache line shared by all lanes on the common path.
            if (Volatile.Read(ref _ambiguousStreak) != 0)
            {
                Interlocked.Exchange(ref _ambiguousStreak, 0);
            }

            return SettlementAction.Ack;
        }
        catch (DelayedRedeliveryRejectedException rejected)
        {
            // Unambiguous: the copy does not exist, so the original is dead-lettered. Reject, not Nack,
            // because the message was not parked by the consumer failing but by the republish being refused.
            LogRejected(
                _logger, _endpointName, ResolveMessageId(message, context), ResolveCorrelationId(message, context), level, rejected.GetType().Name);
            return await DeadLetterAsync(message, context, exception, SettlementAction.Reject, stopToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (stopToken.IsCancellationRequested)
        {
            return SettlementAction.Requeue;
        }
        catch (Exception ex)
        {
            // Ambiguous: the copy may or may not exist. Never Ack (it could lose the message) and never DLQ
            // (it could duplicate it): requeue after a growing backoff.
            LogAmbiguous(
                _logger, _endpointName, ResolveMessageId(message, context), ResolveCorrelationId(message, context), level, ex.GetType().Name);
            return await BackoffThenRequeueAsync(stopToken).ConfigureAwait(false);
        }
    }

    private async ValueTask<SettlementAction> DeadLetterAsync(
        InboundMessage message,
        MessageContext? context,
        Exception exception,
        SettlementAction action,
        CancellationToken stopToken)
    {
        Guid messageId = ResolveMessageId(message, context);
        Guid? correlationId = ResolveCorrelationId(message, context);
        string exceptionType = exception.GetType().Name;

        DeadLetterMiddlewareLogMessages.RoutingToDeadLetter(_logger, messageId, exceptionType);
        LogRoutedToDeadLetter(_logger, _endpointName, messageId, correlationId, exceptionType);

        if (context is not null)
        {
            try
            {
                await _onDeadLetter(context, exception).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stopToken.IsCancellationRequested)
            {
                return SettlementAction.Requeue;
            }
            catch (Exception callbackFailure)
            {
                // The dead-letter hook is best effort: the settlement itself must still happen.
                LogDeadLetterCallbackFailed(_logger, _endpointName, messageId, correlationId, callbackFailure.GetType().Name);
            }
        }

        return action;
    }

    private async ValueTask<SettlementAction> BackoffThenRequeueAsync(CancellationToken stopToken)
    {
        try
        {
            int k = SaturatingIncrement();
            await Task.Delay(BackoffFor(k), _timeProvider, stopToken).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // Cancellation by stop, or anything unexpected from the timer: the outcome is the same, a requeue
            // right now. The stage must never throw out of the settlement.
        }

        return SettlementAction.Requeue;
    }

    private int SaturatingIncrement()
    {
        while (true)
        {
            int current = Volatile.Read(ref _ambiguousStreak);
            int next = current >= MaxBackoffExponent ? MaxBackoffExponent : current + 1;
            if (current == next || Interlocked.CompareExchange(ref _ambiguousStreak, next, current) == current)
            {
                return next;
            }
        }
    }

    // MessageId in logs is always a Guid: the parsed context id when there is a context, otherwise the wire value
    // parsed with Guid.TryParse (anything else, including values with CR/LF, becomes Guid.Empty).
    private static Guid ResolveMessageId(InboundMessage message, MessageContext? context) =>
        context?.MessageId ?? (Guid.TryParse(message.MessageId, out Guid parsed) ? parsed : Guid.Empty);

    // Same rule as the consumer invoker's TryParseGuidHeader: correlation-id header, Guid.TryParse, otherwise null.
    private static Guid? ResolveCorrelationId(InboundMessage message, MessageContext? context)
    {
        IReadOnlyDictionary<string, string> headers = context?.Headers ?? message.Headers;
        return headers.TryGetValue(CorrelationIdHeader, out string? value) && Guid.TryParse(value, out Guid parsed)
            ? parsed
            : null;
    }

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Delayed redelivery of message {MessageId} (correlation {CorrelationId}) on endpoint {EndpointName} to level {Level} has an ambiguous outcome ({ExceptionType}); the copy may exist. Requeuing the original after a backoff.")]
    private static partial void LogAmbiguous(
        ILogger logger, string endpointName, Guid messageId, Guid? correlationId, int level, string exceptionType);

    [LoggerMessage(
        Level = LogLevel.Error,
        Message = "Delayed redelivery of message {MessageId} (correlation {CorrelationId}) on endpoint {EndpointName} to level {Level} was rejected ({ExceptionType}); the copy does not exist. Dead-lettering the original.")]
    private static partial void LogRejected(
        ILogger logger, string endpointName, Guid messageId, Guid? correlationId, int level, string exceptionType);

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Message {MessageId} (correlation {CorrelationId}) on endpoint {EndpointName} reached the deferral limit at level {Level} because its inbox claim stayed active. Dead-lettering.")]
    private static partial void LogDeferralsExhausted(
        ILogger logger, string endpointName, Guid messageId, Guid? correlationId, int level);

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Delayed redelivery stage failed unexpectedly ({ExceptionType}) for message {MessageId} (correlation {CorrelationId}) on endpoint {EndpointName}; the copy may exist. Requeuing the original after a backoff.")]
    private static partial void LogStageFailed(
        ILogger logger, string endpointName, Guid messageId, Guid? correlationId, string exceptionType);

    [LoggerMessage(
        Level = LogLevel.Information,
        Message = "Message {MessageId} (correlation {CorrelationId}) on endpoint {EndpointName} routed to the dead-letter queue by delayed redelivery after {ExceptionType}.")]
    private static partial void LogRoutedToDeadLetter(
        ILogger logger, string endpointName, Guid messageId, Guid? correlationId, string exceptionType);

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "The dead-letter callback failed ({ExceptionType}) for message {MessageId} (correlation {CorrelationId}) on endpoint {EndpointName}; settling anyway.")]
    private static partial void LogDeadLetterCallbackFailed(
        ILogger logger, string endpointName, Guid messageId, Guid? correlationId, string exceptionType);
}
