using System.Collections.Concurrent;
using System.Diagnostics;
using System.Threading.Channels;
using BareWire.Abstractions;
using BareWire.Abstractions.Configuration;
using BareWire.Abstractions.Exceptions;
using BareWire.Abstractions.Observability;
using BareWire.Abstractions.Routing;
using BareWire.Abstractions.Serialization;
using BareWire.Abstractions.Transport;
using BareWire.Configuration;
using BareWire.FlowControl;
using BareWire.Pipeline;
using BareWire.Routing;
using BareWire.Serialization;
using Microsoft.Extensions.Logging;

namespace BareWire.Bus;

internal sealed partial class BareWireBus : IBus
{
    private static readonly IReadOnlyDictionary<string, string> s_emptyHeaders =
        new Dictionary<string, string>();

    private readonly ITransportAdapter? _adapter;
    private readonly IPublishDestinationValidator? _destinationValidator;
    private readonly IOrderedRetryTransport? _orderedRetryTransport;
    private readonly ISerializerResolver _serializerResolver;
    private readonly MessagePipeline _pipeline;
    private readonly FlowController _flowController;
    private readonly PublishFlowControlOptions _publishFlowControl;
    private readonly NonThrowingLogger<BareWireBus> _logger;
    private readonly GuardedInstrumentation _instrumentation;
    private readonly IOutboundMessageInterceptor? _outboundInterceptor;
    private readonly IRoutingKeyResolver _routingKeyResolver;
    private readonly IExchangeResolver _exchangeResolver;
    private readonly IRequestClientFactory? _requestClientFactory;

    private readonly ConcurrentDictionary<Uri, ISendEndpoint> _sendEndpoints = new();
    private readonly Channel<OutgoingMessage> _outgoingChannel;
    private readonly CancellationTokenSource _publishCts = new();

    // Signals that bytes of the budget were freed: the first one to any waiting publisher, the second one to the
    // publisher that has claimed the budget. See ReserveByteBudgetAsync.
    private readonly SemaphoreSlim _bytesSemaphore = new(0, 1);
    private readonly SemaphoreSlim _claimantSemaphore = new(0, 1);
    private int _byteBudgetClaimed;

    private readonly TimeSpan _publisherRetryInitialDelay;
    private readonly int _publisherMaxSendAttempts;

    // Messages and body bytes accepted by ReserveByteBudgetAsync and not sent, discarded or rolled back yet. Changed
    // together by AddPending and ReleasePending.
    private int _pendingMessages;
    private long _pendingBytes;

    // Body bytes of the publishers waiting in ReserveByteBudgetAsync. Only the byte alert uses them.
    private long _waitingBytes;

    // 1 once the 90% alert of that limit was logged, until the backlog falls below 80%.
    private int _messageAlertRaised;
    private int _byteAlertRaised;

    // Publishers that found the byte budget exhausted: counted from before their first wait until their message is in
    // the outgoing channel or in the blocked-writer queue, or until they give up. Read only by IsPublishIdle.
    private int _byteBudgetWaiterCount;

    // DropWrite only: the message a writer is writing that the full channel discarded. The item-dropped callback adds
    // the entry inside this writer's TryWrite and the same writer removes it right after, so there is at most one
    // entry per concurrent writer.
    private readonly ConcurrentDictionary<OutboundMessage, byte> _droppedWrites = new(ReferenceEqualityComparer.Instance);
    private int _droppedWriteCount;

    private readonly BoundedChannelFullMode _outgoingFullMode;

    private Task _publisherTask = Task.CompletedTask;
    // Also closes admission: once set, ReserveByteBudgetAsync lets its waiters through to the completed channel.
    private volatile bool _disposed;

    // Set to 1 from just before the first TryRead of a batch until that batch has been sent (or
    // dropped) — see RunPublisherLoopAsync. Combined with the outgoing channel's own Count, this
    // lets BareWireBusControl's graceful-drain quiescence check (StopAsync) observe whether the
    // publish loop is idle without a dedicated signalling primitive on the hot path.
    private int _batchInFlight;

    // Incremented once per batch taken by the publisher loop (not once per message). Lets the
    // graceful-drain quiescence check detect that a batch passed through the loop between two
    // "idle" observations, even if the channel and the in-flight flag were both momentarily clear
    // in between (see IsPublishIdle remarks).
    private long _publishBatchEpoch;

    // Upper bound for the publisher-loop send retry backoff. The initial delay doubles per
    // consecutive failure up to this cap so a sustained broker outage retries at a steady,
    // non-hammering cadence rather than busy-looping.
    private static readonly TimeSpan s_publisherRetryMaxDelay = TimeSpan.FromSeconds(30);

    // Default maximum send attempts per batch before it is dropped and the loop advances. Bounds
    // retries so a poison batch / sustained outage cannot wedge the bus indefinitely.
    private const int DefaultPublisherMaxSendAttempts = 10;

    // Send attempts in total for a batch with a message the transport reports as not confirmed but retryable (a broker
    // nack). Per batch, not per message: it bounds how long one batch can hold up the loop.
    // Lower than the limit for exceptions: an exception usually means that nothing can be sent, while a nack often
    // concerns one destination (for example a full queue), and the single publisher loop holds up all the others
    // while it waits.
    private const int MaxUnconfirmedSendAttempts = 3;

    // Upper bound for the whole shutdown drain. A transport may wait on broker flow control (for example a
    // blocked RabbitMQ publish connection) for as long as the caller's token allows, so the drain needs its own
    // deadline or a stop would never return. Batches still unsent when it passes are logged and abandoned.
    private static readonly TimeSpan s_defaultShutdownDrainTimeout = TimeSpan.FromSeconds(30);

    private readonly TimeSpan _shutdownDrainTimeout;

    internal BareWireBus(
        ITransportAdapter? adapter,
        ISerializerResolver serializerResolver,
        MessagePipeline pipeline,
        FlowController flowController,
        PublishFlowControlOptions publishFlowControl,
        ILogger<BareWireBus> logger,
        IBareWireInstrumentation instrumentation,
        IRoutingKeyResolver? routingKeyResolver = null,
        IRequestClientFactory? requestClientFactory = null,
        IExchangeResolver? exchangeResolver = null,
        TimeSpan? publisherRetryInitialDelay = null,
        int? publisherMaxSendAttempts = null,
        IOutboundMessageInterceptor? outboundInterceptor = null,
        TimeSpan? shutdownDrainTimeout = null)
    {
        // The adapter is intentionally nullable here (15.3 / C1): when no transport is registered,
        // construction must still succeed so that BareWireBusControl.StartAsync can raise the friendly
        // BareWireConfigurationException FIRST, instead of a raw NRE/InvalidOperationException leaking
        // out during DI graph construction.
        _adapter = adapter;
        _destinationValidator = adapter as IPublishDestinationValidator;
        _orderedRetryTransport = adapter as IOrderedRetryTransport;
        _serializerResolver = serializerResolver ?? throw new ArgumentNullException(nameof(serializerResolver));
        _pipeline = pipeline ?? throw new ArgumentNullException(nameof(pipeline));
        _flowController = flowController ?? throw new ArgumentNullException(nameof(flowController));
        _publishFlowControl = publishFlowControl ?? throw new ArgumentNullException(nameof(publishFlowControl));
        ConfigurationValidator.ValidatePublishFlowControl(publishFlowControl);
        ArgumentNullException.ThrowIfNull(logger);
        ArgumentNullException.ThrowIfNull(instrumentation);

        // Both call code the bus does not control; an exception of theirs must not break the publish accounting or
        // end the publisher loop.
        _logger = new NonThrowingLogger<BareWireBus>(logger);
        _instrumentation = new GuardedInstrumentation(instrumentation, _logger);
        _routingKeyResolver = routingKeyResolver ?? new RoutingKeyResolver();
        _exchangeResolver = exchangeResolver ?? new ExchangeResolver();
        _requestClientFactory = requestClientFactory;
        _outboundInterceptor = outboundInterceptor;

        // Default to a 1s initial backoff in production; tests inject a tiny value for fast,
        // deterministic retry assertions. A non-positive value is coerced to the default.
        _publisherRetryInitialDelay = publisherRetryInitialDelay is { } d && d > TimeSpan.Zero
            ? d
            : TimeSpan.FromSeconds(1);

        // Bound send retries per batch (>= 1). Tests inject a small value; a non-positive value is
        // coerced to the default.
        _publisherMaxSendAttempts = publisherMaxSendAttempts is { } maxAttempts && maxAttempts > 0
            ? maxAttempts
            : DefaultPublisherMaxSendAttempts;

        _shutdownDrainTimeout = shutdownDrainTimeout is { } drain && drain > TimeSpan.Zero
            ? drain
            : s_defaultShutdownDrainTimeout;

        BusId = Guid.NewGuid();

        // R3: the adapter may be null when no transport is registered. Fall back to "none" for the
        // address so construction does not throw before StartAsync raises the friendly configuration
        // exception. The actual missing-transport validation happens in BareWireBusControl.StartAsync.
        string transportName = adapter?.TransportName ?? "none";
        Address = new Uri($"barewire://{transportName.ToLowerInvariant()}/bus/{BusId:N}");

        _outgoingFullMode = publishFlowControl.FullMode;

        _outgoingChannel = Channel.CreateBounded<OutgoingMessage>(
            new BoundedChannelOptions(publishFlowControl.MaxPendingPublishes)
            {
                SingleWriter = false,
                SingleReader = true,
                FullMode = _outgoingFullMode,
            },
            OnOutboundMessageDropped);
    }

    public Guid BusId { get; }
    public Uri Address { get; }

    // Called by BareWireBusControl.StartAsync to begin the background publish loop.
    internal void StartPublishing()
    {
        _publisherTask = RunPublisherLoopAsync(_publishCts.Token);
    }

    /// <summary>
    /// Gets a value indicating whether the publish loop currently has no work: no publisher waits
    /// for the byte budget, the outgoing channel is empty AND no batch is in flight (being handed
    /// to the transport adapter).
    /// </summary>
    /// <remarks>
    /// <see cref="_byteBudgetWaiterCount"/> is read FIRST: a publisher leaves it only after its
    /// message is in the channel or in the blocked-writer queue, so a publisher missing from the
    /// count has already handed its message over to what is read next. Reading it later could
    /// miss a message written between the two reads.
    /// <para>
    /// Then the channel's <c>Count</c> is read, then <see cref="_batchInFlight"/> — in that
    /// order. The publish loop sets <see cref="_batchInFlight"/> to 1 BEFORE the first
    /// <c>TryRead</c> of a batch, so there is no instant where a message has left the channel
    /// (decrementing <c>Count</c>) without <see cref="_batchInFlight"/> already reflecting that a
    /// batch is being processed. Reading in the reverse order could observe the flag as 0 (not
    /// yet set) and the channel as already empty (message just read by a batch that is about to
    /// set the flag), which would falsely report idle. Used only during shutdown (the graceful
    /// drain quiescence check in <see cref="BareWireBusControl.StopAsync"/>) — never on the
    /// per-message publish hot path.
    /// </para>
    /// <para>
    /// Writers blocked on the full channel need no term of their own: the loop refills the channel
    /// from their queue before it sends, so a queued writer implies a non-empty channel or a batch
    /// in flight (see <see cref="AdmitBlockedWriters"/>).
    /// </para>
    /// </remarks>
    internal bool IsPublishIdle =>
        Volatile.Read(ref _byteBudgetWaiterCount) == 0
        && _outgoingChannel.Reader.Count == 0
        && Volatile.Read(ref _batchInFlight) == 0;

    /// <summary>
    /// Constant, bounded value of the <c>endpoint</c> metric tag for responses sent through
    /// <c>RespondAsync</c>: the reply queue name (<c>amq.gen-*</c>, <c>bw.reply.&lt;guid&gt;</c>) is unique
    /// per request client and would otherwise create one metric series per client.
    /// </summary>
    internal const string ResponseEndpointTag = "(reply)";

    /// <summary>Gets whether the bus is closed: every publish fails from now on.</summary>
    internal bool IsClosed => _disposed;

    /// <summary>Gets whether a waiting publisher has claimed the byte budget, so nobody else is admitted.</summary>
    internal bool ByteBudgetClaimed => Volatile.Read(ref _byteBudgetClaimed) != 0;

    /// <summary>Test-only read of the body bytes currently counted against <c>MaxPendingBytes</c>.</summary>
    internal long PendingBytes => Interlocked.Read(ref _pendingBytes);

    /// <summary>
    /// Gets the number of batches the publish loop has taken from the outgoing channel so far.
    /// </summary>
    /// <remarks>
    /// Used by the graceful-drain quiescence check to detect that a batch passed through the loop
    /// between two <see cref="IsPublishIdle"/> observations, even when both observations
    /// individually reported idle — closing the race where a message is published and fully sent
    /// in the gap between two checks.
    /// </remarks>
    internal long PublishBatchEpoch => Interlocked.Read(ref _publishBatchEpoch);

    // ── IPublishEndpoint ─────────────────────────────────────────────────────

    public Task PublishAsync<T>(T message, CancellationToken cancellationToken = default)
        where T : class
        => PublishAsync(message, headers: null, cancellationToken);

    public async Task PublishAsync<T>(T message, IReadOnlyDictionary<string, string>? headers,
        CancellationToken cancellationToken = default)
        where T : class
    {
        ArgumentNullException.ThrowIfNull(message);
        ObjectDisposedException.ThrowIf(_disposed, this);

        string routingKey = _routingKeyResolver.Resolve<T>();
        string messageType = typeof(T).Name;

        // If the caller supplied a "message-id" header, honour it to support inbox deduplication
        // scenarios where the same logical message must be re-published with its original identity.
        // Otherwise generate a fresh identifier.
        Guid messageId =
            headers is not null
            && headers.TryGetValue("message-id", out string? providedId)
            && Guid.TryParse(providedId, out Guid parsedId)
                ? parsedId
                : Guid.NewGuid();

        Activity? activity = _instrumentation.StartPublishActivity(messageType, routingKey, messageId);
        try
        {
            // Start with any custom headers supplied by the caller, then overwrite with framework
            // headers so that BW-MessageType and trace context always take precedence.
            Dictionary<string, string> mergedHeaders = headers is not null
                ? new Dictionary<string, string>(headers)
                : [];

            // Resolved before the header build so an opt-in outbound header contributor (e.g. the MassTransit
            // envelope serializer) can add its own headers after the framework headers and trace context.
            IMessageSerializer serializer = _serializerResolver.Resolve<T>();

            // Framework headers — always override caller-supplied values.
            mergedHeaders["BW-MessageType"] = messageType;
            mergedHeaders["message-id"] = messageId.ToString();
            _instrumentation.InjectTraceContext(activity, mergedHeaders);

            // Inject BW-Exchange from the type→exchange mapping only when the caller has not already
            // provided an explicit BW-Exchange header (precedence: caller header > mapping > DefaultExchange).
            if (!mergedHeaders.ContainsKey("BW-Exchange"))
            {
                string? mappedExchange = _exchangeResolver.Resolve<T>();
                if (mappedExchange is not null)
                    mergedHeaders["BW-Exchange"] = mappedExchange;
            }

            ContributeOutboundHeaders(serializer, mergedHeaders);

            // Fail here, where the caller sees it and the message type is known. The publisher loop can only log.
            if (_destinationValidator is not null && !mergedHeaders.ContainsKey("BW-Exchange"))
                _destinationValidator.ThrowIfNoDefaultDestination(typeof(T));

            OutboundMessage outbound = MessagePipeline.ProcessOutboundAsync(
                message,
                serializer,
                routingKey,
                mergedHeaders,
                cancellationToken);

            // Captured messages (e.g. buffered by the transactional outbox) skip the byte budget and the
            // publish metrics; the interceptor owns their delivery. One null check when none is registered.
            if (_outboundInterceptor is { IsCapturing: true } && TryIntercept(outbound, messageType))
                return;

            bool waited = await ReserveByteBudgetAsync(outbound.Body.Length, cancellationToken).ConfigureAwait(false);
            ValueTask<bool> write;
            try
            {
                _instrumentation.RecordPublishPending(routingKey, +1);
                CheckPublishHealthAlert();

                write = WriteOutboundAsync(
                    _outgoingChannel.Writer, new OutgoingMessage(outbound), messageType, cancellationToken);
            }
            finally
            {
                LeaveByteBudgetWait(waited);
            }

            if (await write.ConfigureAwait(false))
            {
                _instrumentation.RecordPublish(routingKey, messageType, outbound.Body.Length);
            }
        }
        finally
        {
            _instrumentation.StopActivity(activity);
        }
    }

    public async Task PublishRawAsync(
        ReadOnlyMemory<byte> payload,
        string contentType,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(contentType);
        ObjectDisposedException.ThrowIf(_disposed, this);

        const string rawMessageType = "raw";
        const string rawEndpoint = "";

        Activity? activity = _instrumentation.StartPublishActivity(rawMessageType, rawEndpoint, Guid.Empty);
        try
        {
            // A header dictionary is allocated only when a trace is active; otherwise the shared empty one is used.
            IReadOnlyDictionary<string, string> headers = s_emptyHeaders;
            if (activity is not null)
            {
                Dictionary<string, string> traceHeaders = [];
                _instrumentation.InjectTraceContext(activity, traceHeaders);
                headers = traceHeaders;
            }

            OutboundMessage outbound = new(
                routingKey: rawEndpoint,
                headers: headers,
                body: payload,
                contentType: contentType);

            // The raw path hands the caller's buffer to the transport zero-copy. An interceptor may retain the
            // message beyond this call, so it receives an owned copy; the copy exists only when one is registered.
            if (_outboundInterceptor is { IsCapturing: true } && TryInterceptRaw(outbound, rawMessageType))
                return;

            bool waited = await ReserveByteBudgetAsync(outbound.Body.Length, cancellationToken).ConfigureAwait(false);
            ValueTask<bool> write;
            try
            {
                _instrumentation.RecordPublishPending(rawEndpoint, +1);
                CheckPublishHealthAlert();

                write = WriteOutboundAsync(
                    _outgoingChannel.Writer, new OutgoingMessage(outbound), rawMessageType, cancellationToken);
            }
            finally
            {
                LeaveByteBudgetWait(waited);
            }

            if (await write.ConfigureAwait(false))
            {
                _instrumentation.RecordPublish(rawEndpoint, rawMessageType, outbound.Body.Length);
            }
        }
        finally
        {
            _instrumentation.StopActivity(activity);
        }
    }

    // Lets an opt-in serializer add its own headers (e.g. MT-Activity-Id) after framework headers and trace context.
    private static void ContributeOutboundHeaders(object? source, Dictionary<string, string> headers)
    {
        if (source is IOutboundHeaderContributor contributor)
            contributor.ContributeHeaders(headers);
    }

    // ── ISendEndpointProvider ────────────────────────────────────────────────

    public Task<ISendEndpoint> GetSendEndpoint(Uri address, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(address);
        ObjectDisposedException.ThrowIf(_disposed, this);

        // Reply addresses come from the incoming request: a queue:// address names a reply queue the
        // sender picked, and a query (such as correlation-id) makes the address unique per response.
        // Caching them would add entries that grow with traffic and are never removed.
        if (address.IsAbsoluteUri
            && (address.Scheme.Equals("queue", StringComparison.OrdinalIgnoreCase) || address.Query.Length > 0))
        {
            return Task.FromResult<ISendEndpoint>(
                new BareWireSendEndpoint(address, _serializerResolver, _outgoingChannel.Writer, this));
        }

        ISendEndpoint endpoint = _sendEndpoints.GetOrAdd(
            address,
            static (uri, state) => new BareWireSendEndpoint(
                uri, state._serializerResolver, state._outgoingChannel.Writer, state.Bus),
            (_serializerResolver, _outgoingChannel, Bus: this));

        return Task.FromResult(endpoint);
    }

    // ── Outbound interception ────────────────────────────────────────────────

    // Offers the message to the registered interceptor. Callers must check _outboundInterceptor?.IsCapturing first.
    private bool TryIntercept(OutboundMessage outbound, string messageType)
    {
        if (!_outboundInterceptor!.TryIntercept(outbound))
            return false;

        _instrumentation.RecordPublishIntercepted(outbound.RoutingKey, messageType);

        if (_logger.IsEnabled(LogLevel.Debug))
        {
            outbound.Headers.TryGetValue("message-id", out string? messageId);
            LogMessageIntercepted(_logger, messageId ?? string.Empty, messageType);
        }

        return true;
    }

    // Raw variant: the interceptor is offered an owned copy of the payload (callers have already confirmed
    // IsCapturing). When it declines anyway (race), the original zero-copy message continues down the normal
    // path, so the copy is simply discarded.
    private bool TryInterceptRaw(OutboundMessage outbound, string messageType)
    {
        OutboundMessage owned = new(
            outbound.RoutingKey,
            outbound.Headers,
            outbound.Body.ToArray(),
            outbound.ContentType);

        return TryIntercept(owned, messageType);
    }

    // ── IBus ─────────────────────────────────────────────────────────────────

    /// <inheritdoc/>
    public async ValueTask<IRequestClient<T>> CreateRequestClientAsync<T>(
        CancellationToken cancellationToken = default) where T : class
    {
        if (_requestClientFactory is null)
            throw new NotSupportedException(
                "Request client requires a transport adapter that supports temporary response queues. " +
                "Register a transport that implements IRequestClientFactory (e.g. AddBareWireRabbitMq).");

        return await _requestClientFactory.CreateRequestClientAsync<T>(cancellationToken)
            .ConfigureAwait(false);
    }

    public IDisposable ConnectReceiveEndpoint(string queueName, Action<IReceiveEndpointConfigurator> configure)
        => throw new NotSupportedException("Dynamic receive endpoints are not yet supported.");

    // ── IAsyncDisposable / IDisposable ────────────────────────────────────────

    public async ValueTask DisposeAsync()
    {
        // Full fence: pairs with the _disposed check before each wait in ReserveByteBudgetAsync.
        if (Interlocked.Exchange(ref _disposed, true))
            return;

        // The channel completes BEFORE the publisher loop is cancelled: a message that entered the channel is then
        // always seen by the drain. The other way round, a write accepted after the drain would be reported as
        // published and never sent.
        FailBlockedWriters();
        _outgoingChannel.Writer.TryComplete();
        ReleaseByteSemaphore();
        _publishCts.Cancel();

        try
        {
            await _publisherTask.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Expected during graceful shutdown.
        }
        catch (Exception ex)
        {
            LogPublisherLoopError(_logger, ex);
        }

        // The byte budget semaphores are not disposed: publishers still waking up in ReserveByteBudgetAsync would get
        // an ObjectDisposedException. They hold no unmanaged resource (AvailableWaitHandle is never used).
        _publishCts.Dispose();
    }

    public void Dispose()
    {
        DisposeAsync().AsTask().GetAwaiter().GetResult();
    }

    // ── Background publisher loop ─────────────────────────────────────────────

    private async Task RunPublisherLoopAsync(CancellationToken ct)
    {
        // The publisher loop is only started by BareWireBusControl.StartAsync AFTER configuration
        // validation has confirmed a transport adapter is registered, so _adapter is guaranteed
        // non-null here (15.3 / C1). Capture a non-null local to keep the send sites warning-free
        // under TreatWarningsAsErrors.
        ITransportAdapter adapter = _adapter!;

        const int maxBatchSize = 64;
        List<OutgoingMessage> batch = new(maxBatchSize);

        try
        {
            while (await _outgoingChannel.Reader.WaitToReadAsync(ct).ConfigureAwait(false))
            {
                // Set BEFORE the first TryRead of this batch — see IsPublishIdle remarks. Cleared
                // in the finally block below once the batch has been sent (or dropped).
                Interlocked.Exchange(ref _batchInFlight, 1);
                Interlocked.Increment(ref _publishBatchEpoch);

                try
                {
                    while (batch.Count < maxBatchSize && _outgoingChannel.Reader.TryRead(out OutgoingMessage msg))
                        batch.Add(msg);

                    AdmitBlockedWriters(batch, maxBatchSize);

                    if (batch.Count == 0)
                        continue;

                    await SendBatchWithRetryAsync(adapter, batch, ct).ConfigureAwait(false);
                    ReleaseBatch(batch);
                    batch.Clear();
                }
                finally
                {
                    Volatile.Write(ref _batchInFlight, 0);
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Graceful shutdown — drain remaining items. The whole drain shares one deadline, so a transport that
            // waits on broker flow control cannot keep the shutdown from returning.
            using CancellationTokenSource drainCts = new(_shutdownDrainTimeout);
            CancellationToken drainToken = drainCts.Token;

            while (_outgoingChannel.Reader.TryRead(out OutgoingMessage remaining))
            {
                batch.Add(remaining);

                if (batch.Count >= maxBatchSize)
                {
                    await SendDrainedBatchAsync(adapter, batch, drainToken).ConfigureAwait(false);

                    // Sent or lost: there is no further attempt after the drain, so nothing is pending any more.
                    ReleaseBatch(batch);
                    batch.Clear();
                }
            }

            if (batch.Count > 0)
            {
                await SendDrainedBatchAsync(adapter, batch, drainToken).ConfigureAwait(false);
                ReleaseBatch(batch);
            }
        }
    }

    // One attempt only: the bus is stopping.
    private async Task SendDrainedBatchAsync(
        ITransportAdapter adapter, List<OutgoingMessage> batch, CancellationToken drainToken)
    {
        try
        {
            IReadOnlyList<SendResult> results =
                await adapter.SendBatchAsync(TakeSnapshot(batch), drainToken).ConfigureAwait(false);

            if (HasUnconfirmed(results))
                SettleUnconfirmed(batch, results, attempt: 1, keepRetryable: false);
        }
        catch (Exception ex)
        {
            LogDrainError(_logger, ex);
        }
    }

    // A snapshot, so the adapter sees a stable collection even after the batch is changed or cleared.
    private static OutboundMessage[] TakeSnapshot(List<OutgoingMessage> batch)
    {
        OutboundMessage[] snapshot = new OutboundMessage[batch.Count];
        for (int i = 0; i < snapshot.Length; i++)
            snapshot[i] = batch[i].Message;

        return snapshot;
    }

    // Sends a batch, retrying TRANSIENT transport failures with bounded exponential backoff so a
    // single transient failure cannot permanently kill the publisher loop. Two guards prevent one
    // bad batch from wedging the whole bus (which a naive retry-everything-forever loop would do):
    //   1. Deterministic failures (configuration / validation / serialization / unknown-payload)
    //      cannot succeed on retry, so they are dropped on the first occurrence.
    //   2. Otherwise retries are bounded by _publisherMaxSendAttempts; once exhausted the batch is
    //      dropped (e.g. a sustained outage or a poison message that always throws a transport
    //      exception, such as a missing SQS MessageGroupId or Pub/Sub ordering key).
    // A dropped batch is logged at Error level (a clear failure signal — these messages are not
    // delivered) and the loop ADVANCES so subsequent messages keep flowing. Callers always
    // decrement pending-byte accounting afterwards (the bytes leave the channel whether the batch
    // was sent or dropped), which also releases publish backpressure. The batch is retained across
    // retries (no message is dropped while retrying). Cancellation (shutdown) propagates out as
    // OperationCanceledException so the outer graceful-drain handler takes over.
    // A batch that was sent can still contain messages the transport did not confirm. Those it marks as retryable are
    // sent again, in at most MaxUnconfirmedSendAttempts attempts of the batch; every other message leaves the batch at
    // once, so neither a later attempt nor the shutdown drain sends a confirmed message twice. Every attempt but the
    // last stops at the first retryable refusal, so no later message overtakes the one that is sent again. The last one
    // sends everything: a message refused there leaves a gap, but nothing arrives out of order.
    private async Task SendBatchWithRetryAsync(
        ITransportAdapter adapter,
        List<OutgoingMessage> batch,
        CancellationToken ct)
    {
        OutboundMessage[] snapshot = TakeSnapshot(batch);
        TimeSpan unconfirmedDelay = _publisherRetryInitialDelay;
        int unconfirmedAttempt = 0;
        TimeSpan delay = _publisherRetryInitialDelay;
        int attempt = 0;

        while (true)
        {
            IReadOnlyList<SendResult> results;
            try
            {
                bool lastAttempt = unconfirmedAttempt + 1 >= MaxUnconfirmedSendAttempts;
                results = _orderedRetryTransport is not null && !lastAttempt
                    ? await _orderedRetryTransport.SendBatchUntilRefusedAsync(snapshot, ct).ConfigureAwait(false)
                    : await adapter.SendBatchAsync(snapshot, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                // Graceful shutdown — let the outer drain handler take over instead of retrying.
                throw;
            }
            catch (Exception ex) when (IsNonRetryable(ex))
            {
                // Deterministic failure — retrying cannot help. Drop this batch (with a loud error)
                // so one poison message cannot wedge the publisher loop forever.
                LogPublisherBatchDropped(_logger, snapshot.Length, attempt + 1, ex);
                return;
            }
            catch (Exception ex)
            {
                attempt++;

                if (attempt >= _publisherMaxSendAttempts)
                {
                    // Bounded retry exhausted (sustained outage or always-failing batch). Drop it
                    // and advance so the bus keeps publishing other messages instead of stalling.
                    LogPublisherBatchDropped(_logger, snapshot.Length, attempt, ex);
                    return;
                }

                // Explicit handling: log and retry with backoff. The loop stays alive so a transient
                // broker outage does not become a permanent publish outage.
                LogPublisherSendRetry(_logger, attempt, delay.TotalMilliseconds, ex);

                await Task.Delay(delay, ct).ConfigureAwait(false);

                delay = delay < s_publisherRetryMaxDelay
                    ? TimeSpan.FromTicks(Math.Min(delay.Ticks * 2, s_publisherRetryMaxDelay.Ticks))
                    : s_publisherRetryMaxDelay;
                continue;
            }

            if (!HasUnconfirmed(results))
                return;

            unconfirmedAttempt++;
            SettleUnconfirmed(
                batch,
                results,
                unconfirmedAttempt,
                keepRetryable: unconfirmedAttempt < MaxUnconfirmedSendAttempts);

            if (batch.Count == 0)
                return;

            LogPublisherUnconfirmedRetry(
                _logger,
                batch.Count,
                unconfirmedAttempt,
                MaxUnconfirmedSendAttempts,
                unconfirmedDelay.TotalMilliseconds);
            snapshot = TakeSnapshot(batch);

            await Task.Delay(unconfirmedDelay, ct).ConfigureAwait(false);
            unconfirmedDelay *= 2;
        }
    }

    // Runs for every batch, so it must not allocate. An adapter that returns fewer results than messages says nothing
    // about the rest; those count as sent.
    private static bool HasUnconfirmed(IReadOnlyList<SendResult> results)
    {
        for (int i = 0; i < results.Count; i++)
        {
            if (!results[i].IsConfirmed)
                return true;
        }

        return false;
    }

    // Leaves in the batch, in order, only the messages worth another attempt and releases the others. Those that stay
    // unconfirmed are lost: each one is counted, and the log gets one entry per message type and routing key, so a
    // full destination does not flood it.
    private void SettleUnconfirmed(
        List<OutgoingMessage> batch, IReadOnlyList<SendResult> results, int attempt, bool keepRetryable)
    {
        List<OutgoingMessage> settled = new(batch.Count);
        Dictionary<(string MessageType, string RoutingKey), int> lost = [];
        int kept = 0;

        for (int i = 0; i < batch.Count; i++)
        {
            OutgoingMessage outgoing = batch[i];
            SendResult? result = i < results.Count ? results[i] : null;

            if (keepRetryable && result is { IsConfirmed: false, IsRetryable: true })
            {
                batch[kept++] = outgoing;
                continue;
            }

            settled.Add(outgoing);
            if (result is not { IsConfirmed: false })
                continue;

            string messageType = GetMessageTypeTag(outgoing.Message);
            _instrumentation.RecordPublishRejected(outgoing.MetricEndpoint, messageType);

            (string, string) key = (messageType, outgoing.Message.RoutingKey);
            lost[key] = lost.GetValueOrDefault(key) + 1;
        }

        batch.RemoveRange(kept, batch.Count - kept);
        ReleaseBatch(settled);

        foreach (((string messageType, string routingKey), int count) in lost)
            LogPublishNotConfirmed(_logger, count, messageType, routingKey, attempt);
    }

    private static string GetMessageTypeTag(OutboundMessage message) =>
        message.Headers.TryGetValue("BW-MessageType", out string? type) ? type : "unknown";

    // Classifies deterministic, non-retryable failures: configuration/validation/serialization
    // errors that will fail identically on every retry. These are dropped immediately rather than
    // retried. Transport-level exceptions (including transient connection failures) are NOT listed
    // here — they go through the bounded-retry path, since some are transient and the few that are
    // deterministic (e.g. a missing SQS MessageGroupId) are still bounded by the retry cap.
    private static bool IsNonRetryable(Exception ex) =>
        ex is BareWireConfigurationException
            or BareWireSerializationException
            or UnknownPayloadException
            or ArgumentException
            or NotSupportedException;

    // One log entry when the backlog reaches 90% of a limit. The next one needs a drop below 80% first (see
    // RearmAlerts), so a backlog hovering at the threshold does not flood the log.
    private void CheckPublishHealthAlert()
    {
        // Without the message being published now. Counts the batch being sent as well, like the byte counter.
        int pending = Volatile.Read(ref _pendingMessages) - 1;
        double utilization = (double)pending / _publishFlowControl.MaxPendingPublishes * 100.0;
        if (TryRaiseAlert(ref _messageAlertRaised, utilization))
            LogPublishBackpressureAlert(_logger, utilization, pending, _publishFlowControl.MaxPendingPublishes);

        long backlogBytes = ReadBacklogBytes();
        double bytesUtilization = (double)backlogBytes / _publishFlowControl.MaxPendingBytes * 100.0;
        if (TryRaiseAlert(ref _byteAlertRaised, bytesUtilization))
        {
            LogPublishBackpressureByteAlert(
                _logger, bytesUtilization, backlogBytes, _publishFlowControl.MaxPendingBytes);
        }

        static bool TryRaiseAlert(ref int raised, double utilization) =>
            utilization >= 90.0
            && Volatile.Read(ref raised) == 0
            && Interlocked.CompareExchange(ref raised, 1, 0) == 0;
    }

    private void RearmAlerts()
    {
        Rearm(ref _messageAlertRaised, Volatile.Read(ref _pendingMessages), _publishFlowControl.MaxPendingPublishes);
        Rearm(ref _byteAlertRaised, ReadBacklogBytes(), _publishFlowControl.MaxPendingBytes);

        static void Rearm(ref int raised, double used, double limit)
        {
            if (Volatile.Read(ref raised) != 0 && used / limit < 0.8)
                Volatile.Write(ref raised, 0);
        }
    }

    // Pending bytes plus those of the publishers waiting for the budget. Without the latter every sent batch would look
    // like the end of the overload. The waiting bytes are read first: an admitted publisher adds its bytes to the
    // pending ones before it leaves the waiting ones, so it is never missed.
    private long ReadBacklogBytes()
    {
        long waiting = Interlocked.Read(ref _waitingBytes);
        return waiting + Interlocked.Read(ref _pendingBytes);
    }

    // ── Byte-level tracking helpers ───────────────────────────────────────────

    /// <summary>
    /// Waits asynchronously until the byte budget allows the given payload length, then reserves the bytes.
    /// Only waits when <see cref="BoundedChannelFullMode.Wait"/> is configured.
    /// </summary>
    /// <remarks>
    /// Freed bytes wake one waiting publisher. Once admitted it wakes the next one while the budget has room, so one
    /// sent batch admits everybody who fits. New publishers may overtake the waiting ones, which is faster, but a
    /// steady flow of small messages could then keep a large one out forever. A publisher that was woken and still
    /// does not fit therefore claims the budget: nobody else is admitted until it has passed or given up.
    /// The budget is a soft limit. A message larger than the whole budget passes once nothing else is pending,
    /// otherwise it would wait forever. The check and the reservation are separate steps, so publishers that check
    /// at the same moment can pass together.
    /// </remarks>
    /// <returns>
    /// <see langword="true"/> when the publisher had to wait and is still counted in
    /// <see cref="_byteBudgetWaiterCount"/>: the caller writes the message, then calls
    /// <see cref="LeaveByteBudgetWait"/>.
    /// </returns>
    private async ValueTask<bool> ReserveByteBudgetAsync(long bodyLength, CancellationToken cancellationToken)
    {
        if (_publishFlowControl.FullMode != BoundedChannelFullMode.Wait
            || (!ByteBudgetClaimed && FitsByteBudget(bodyLength)))
        {
            AddPending(bodyLength);
            return false;
        }

        Interlocked.Increment(ref _byteBudgetWaiterCount);
        Interlocked.Add(ref _waitingBytes, bodyLength);
        bool woken = false;
        bool claimed = false;
        try
        {
            CheckPublishHealthAlert();

            // Once the bus is closing nobody waits: the write fails on the completed channel, and its rollback wakes
            // the next publisher.
            while (!_disposed && !((claimed || !ByteBudgetClaimed) && FitsByteBudget(bodyLength)))
            {
                if (woken && !claimed && Interlocked.CompareExchange(ref _byteBudgetClaimed, 1, 0) == 0)
                {
                    // Bytes freed before the claim were signalled to the others, so look again before waiting.
                    claimed = true;
                    continue;
                }

                await (claimed ? _claimantSemaphore : _bytesSemaphore).WaitAsync(cancellationToken)
                    .ConfigureAwait(false);
                woken = true;
            }

            AddPending(bodyLength);
            Interlocked.Add(ref _waitingBytes, -bodyLength);
        }
        catch
        {
            // Cancelled: the publisher gives up and its message is never written.
            Interlocked.Decrement(ref _byteBudgetWaiterCount);
            Interlocked.Add(ref _waitingBytes, -bodyLength);
            RearmAlerts();
            throw;
        }
        finally
        {
            if (claimed)
                Interlocked.Exchange(ref _byteBudgetClaimed, 0);

            if (Interlocked.Read(ref _pendingBytes) < _publishFlowControl.MaxPendingBytes)
                ReleaseByteSemaphore();
        }

        return true;
    }

    private bool FitsByteBudget(long bodyLength)
    {
        long pendingBytes = Interlocked.Read(ref _pendingBytes);
        return pendingBytes == 0 || pendingBytes + bodyLength <= _publishFlowControl.MaxPendingBytes;
    }

    // Called once the message is in the channel or in the blocked-writer queue, or the write failed.
    private void LeaveByteBudgetWait(bool waited)
    {
        if (waited)
            Interlocked.Decrement(ref _byteBudgetWaiterCount);
    }

    private void ReleaseBatch(List<OutgoingMessage> batch)
    {
        long batchTotalBytes = 0L;
        foreach (OutgoingMessage outgoing in batch)
        {
            batchTotalBytes += outgoing.Message.Body.Length;
            _instrumentation.RecordPublishPending(outgoing.MetricEndpoint, -1);
        }

        ReleasePending(batch.Count, batchTotalBytes);
    }

    private void AddPending(long bodyLength)
    {
        Interlocked.Increment(ref _pendingMessages);
        Interlocked.Add(ref _pendingBytes, bodyLength);
    }

    private void ReleasePending(int messages, long bytes)
    {
        Interlocked.Add(ref _pendingMessages, -messages);
        Interlocked.Add(ref _pendingBytes, -bytes);
        RearmAlerts();

        // Signal a waiter in ReserveByteBudgetAsync that space may be available.
        ReleaseByteSemaphore();
    }

    // Runs synchronously inside some writer's TryWrite, only in the Drop modes. Reads the mode from
    // _outgoingFullMode, never from the mutable PublishFlowControlOptions. Bookkeeping first, instrumentation last.
    private void OnOutboundMessageDropped(OutgoingMessage dropped)
    {
        ReleasePending(messages: 1, dropped.Message.Body.Length);

        if (_outgoingFullMode == BoundedChannelFullMode.DropWrite)
        {
            // No instrumentation here: the writer records pending -1 and the rejection in CompleteOutboundWrite.
            _droppedWrites.TryAdd(dropped.Message, 0);
            Interlocked.Increment(ref _droppedWriteCount);
            return;
        }

        _instrumentation.RecordPublishPending(dropped.MetricEndpoint, -1);
        _instrumentation.RecordPublishRejected(dropped.MetricEndpoint, GetMessageTypeTag(dropped.Message));
    }

    // Not async: no state machine and no allocation when TryWrite accepts the message.
    // Returns false when DropWrite discarded this very message; the caller then skips RecordPublish.
    // In the Drop modes TryWrite returns false only for a completed channel.
    private ValueTask<bool> WriteOutboundAsync(
        ChannelWriter<OutgoingMessage> writer,
        OutgoingMessage outgoing,
        string messageType,
        CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            // WriteAsync used to refuse an already-cancelled token; keep that contract.
            RollbackRefusedWrite(outgoing);
            return ValueTask.FromCanceled<bool>(cancellationToken);
        }

        // Lock-free while nobody is queued; a queued writer is waiting for space, so do not overtake it.
        if (Volatile.Read(ref _waiterCount) == 0 && writer.TryWrite(outgoing))
            return new ValueTask<bool>(CompleteOutboundWrite(outgoing, messageType));

        return WriteBlocked(writer, outgoing, messageType, cancellationToken);
    }

    private bool CompleteOutboundWrite(OutgoingMessage outgoing, string messageType)
    {
        if (!TryConsumeDroppedWrite(outgoing.Message))
            return true;

        _instrumentation.RecordPublishPending(outgoing.MetricEndpoint, -1);
        _instrumentation.RecordPublishRejected(outgoing.MetricEndpoint, messageType);
        return false;
    }

    // The message never entered the channel. Bookkeeping first, instrumentation last.
    // No RecordPublish and no RecordPublishRejected: nothing was published and nothing was discarded.
    private void RollbackRefusedWrite(OutgoingMessage outgoing)
    {
        ReleasePending(messages: 1, outgoing.Message.Body.Length);

        _instrumentation.RecordPublishPending(outgoing.MetricEndpoint, -1);
    }

    private bool TryConsumeDroppedWrite(OutboundMessage outbound)
    {
        if (Volatile.Read(ref _droppedWriteCount) == 0)
            return false;

        if (!_droppedWrites.TryRemove(outbound, out _))
            return false;

        Interlocked.Decrement(ref _droppedWriteCount);
        return true;
    }

    private void ReleaseByteSemaphore()
    {
        // Full fence: pairs with the claim in ReserveByteBudgetAsync. Either the bytes freed before this call are seen
        // by the claimant, or the claim is seen here.
        bool claimed = Interlocked.CompareExchange(ref _byteBudgetClaimed, 0, 0) != 0;
        SemaphoreSlim semaphore = claimed ? _claimantSemaphore : _bytesSemaphore;

        try
        {
            if (semaphore.CurrentCount == 0)
                semaphore.Release();
        }
        catch (SemaphoreFullException)
        {
            // Already at max count (1). Another thread beat us — no-op.
        }
    }

    // ── Logger messages ───────────────────────────────────────────────────────

    // Deliberately limited to the message id and type name: never the body, the headers or any lock owner.
    [LoggerMessage(Level = LogLevel.Debug,
        Message = "Outbound message {MessageId} of type {MessageType} was captured by the outbound message interceptor.")]
    private static partial void LogMessageIntercepted(ILogger logger, string messageId, string messageType);

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "Publish channel back-pressure alert: {Utilization:F1}% capacity used ({Pending}/{Capacity} pending).")]
    private static partial void LogPublishBackpressureAlert(
        ILogger logger, double utilization, int pending, int capacity);

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "Publish byte back-pressure alert: {BytesUtilization:F1}% of the byte budget needed " +
                  "({BacklogBytes}/{MaxBytes} bytes pending or waiting).")]
    private static partial void LogPublishBackpressureByteAlert(
        ILogger logger, double bytesUtilization, long backlogBytes, long maxBytes);

    [LoggerMessage(Level = LogLevel.Error,
        Message = "Publisher loop terminated with unexpected error.")]
    private static partial void LogPublisherLoopError(ILogger logger, Exception ex);

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "Publisher batch send failed (attempt {Attempt}); retrying after {DelayMs:F0} ms. " +
                  "The batch is retained — no messages were dropped.")]
    private static partial void LogPublisherSendRetry(ILogger logger, int attempt, double delayMs, Exception ex);

    [LoggerMessage(Level = LogLevel.Error,
        Message = "Publisher dropped a batch of {MessageCount} message(s) after {Attempts} attempt(s) — " +
                  "the failure is non-retryable or the retry limit was exhausted. These messages were " +
                  "NOT delivered; the publisher loop continues with subsequent messages.")]
    private static partial void LogPublisherBatchDropped(ILogger logger, int messageCount, int attempts, Exception ex);

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "The broker refused a message (batch attempt {Attempt} of {MaxAttempts}). It and the messages " +
                  "behind it ({MessageCount} in total) are held back to keep their order and are sent after " +
                  "{DelayMs:F0} ms.")]
    private static partial void LogPublisherUnconfirmedRetry(
        ILogger logger, int messageCount, int attempt, int maxAttempts, double delayMs);

    [LoggerMessage(Level = LogLevel.Error,
        Message = "The transport did not confirm {MessageCount} message(s) of type '{MessageType}' with routing key " +
                  "'{RoutingKey}' after {Attempts} batch attempt(s). They may be lost and will NOT be sent again; " +
                  "the publisher loop continues with subsequent messages.")]
    private static partial void LogPublishNotConfirmed(
        ILogger logger, int messageCount, string messageType, string routingKey, int attempts);

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "Error draining outgoing channel during shutdown.")]
    private static partial void LogDrainError(ILogger logger, Exception ex);

    // ── Outgoing channel item ─────────────────────────────────────────────────

    // One item of the outgoing channel: the transport message and whether it is a response. Every pending +1, its -1
    // and the rejection read the tag from here, so they always agree.
    private readonly struct OutgoingMessage(OutboundMessage message, bool isResponse = false)
    {
        internal OutboundMessage Message { get; } = message;

        // The endpoint tag of the publish metrics. A response goes to a reply queue named by the sender of the
        // request, so its routing key would let a sender create any number of metric series.
        internal string MetricEndpoint => isResponse ? ResponseEndpointTag : Message.RoutingKey;
    }

    // ── Inner send-endpoint ───────────────────────────────────────────────────

    private sealed class BareWireSendEndpoint : ISendEndpoint, IContributingSendEndpoint, IResponseSendEndpoint
    {
        private readonly ISerializerResolver _serializerResolver;
        private readonly ChannelWriter<OutgoingMessage> _channelWriter;
        private readonly BareWireBus _bus;

        // Span tag value for messaging.destination: scheme, host and path only — never user info or query string
        // (which can carry credentials or the correlation id). Computed once per endpoint instance.
        private readonly string _destination;

        internal BareWireSendEndpoint(
            Uri address,
            ISerializerResolver serializerResolver,
            ChannelWriter<OutgoingMessage> channelWriter,
            BareWireBus bus)
        {
            _bus = bus ?? throw new ArgumentNullException(nameof(bus));
            Address = address ?? throw new ArgumentNullException(nameof(address));
            _serializerResolver = serializerResolver ?? throw new ArgumentNullException(nameof(serializerResolver));
            _channelWriter = channelWriter ?? throw new ArgumentNullException(nameof(channelWriter));
            _destination = address.GetComponents(
                UriComponents.Scheme | UriComponents.Host | UriComponents.Path,
                UriFormat.UriEscaped);
        }

        public Uri Address { get; }

        public Task SendAsync<T>(T message, CancellationToken cancellationToken = default)
            where T : class
            => SendCoreAsync(message, isResponse: false, cancellationToken);

        public Task SendResponseAsync<T>(T response, CancellationToken cancellationToken = default)
            where T : class
            => SendCoreAsync(response, isResponse: true, cancellationToken);

        private async Task SendCoreAsync<T>(T message, bool isResponse, CancellationToken cancellationToken)
            where T : class
        {
            ArgumentNullException.ThrowIfNull(message);
            ObjectDisposedException.ThrowIf(_bus._disposed, _bus);

            string routingKey = Address.AbsolutePath.TrimStart('/');
            Dictionary<string, string>? headers = null;

            // queue: scheme indicates direct-to-queue delivery via the AMQP default exchange ("").
            if (Address.Scheme.Equals("queue", StringComparison.OrdinalIgnoreCase))
            {
                headers = new Dictionary<string, string> { ["BW-Exchange"] = "" };

                // Extract correlation-id from query string if present.
                string query = Address.Query;
                if (!string.IsNullOrEmpty(query))
                {
                    // Remove leading '?' for parsing, then split into individual key=value pairs.
                    string queryContent = query.StartsWith('?') ? query[1..] : query;
                    foreach (string part in queryContent.Split('&', StringSplitOptions.RemoveEmptyEntries))
                    {
                        int eqIdx = part.IndexOf('=');
                        if (eqIdx < 0)
                            continue;

                        string key = Uri.UnescapeDataString(part[..eqIdx]);
                        string value = Uri.UnescapeDataString(part[(eqIdx + 1)..]);

                        if (key.Equals("correlation-id", StringComparison.OrdinalIgnoreCase))
                        {
                            headers["correlation-id"] = value;
                        }
                    }
                }
            }
            else if (Address.Scheme.Equals("exchange", StringComparison.OrdinalIgnoreCase))
            {
                // exchange: scheme routes to a named exchange; fanout exchanges don't use routing keys.
                headers = new Dictionary<string, string> { ["BW-Exchange"] = routingKey };
                routingKey = string.Empty;
            }

            IMessageSerializer serializer = _serializerResolver.Resolve<T>();

            Activity? activity = _bus._instrumentation.StartPublishActivity(typeof(T).Name, _destination, Guid.Empty);
            try
            {
                // Trace headers (and anything a contributor derives from them) exist only when a trace is active,
                // so an untraced send allocates nothing extra.
                if (activity is not null)
                {
                    headers ??= [];
                    _bus._instrumentation.InjectTraceContext(activity, headers);
                    ContributeOutboundHeaders(serializer, headers);
                }

                OutboundMessage outbound = MessagePipeline.ProcessOutboundAsync(
                    message,
                    serializer,
                    routingKey,
                    headers: headers,
                    cancellationToken);

                if (_bus._outboundInterceptor is { IsCapturing: true } && _bus.TryIntercept(outbound, typeof(T).Name))
                    return;

                // Same order as PublishAsync<T>; the pending +1 pairs with the -1 in ReleaseBatch.
                bool waited = await _bus.ReserveByteBudgetAsync(outbound.Body.Length, cancellationToken)
                    .ConfigureAwait(false);
                OutgoingMessage outgoing = new(outbound, isResponse);
                ValueTask<bool> write;
                try
                {
                    _bus._instrumentation.RecordPublishPending(outgoing.MetricEndpoint, +1);
                    _bus.CheckPublishHealthAlert();

                    write = _bus.WriteOutboundAsync(_channelWriter, outgoing, typeof(T).Name, cancellationToken);
                }
                finally
                {
                    _bus.LeaveByteBudgetWait(waited);
                }

                if (await write.ConfigureAwait(false))
                {
                    _bus._instrumentation.RecordPublish(outgoing.MetricEndpoint, typeof(T).Name, outbound.Body.Length);
                }
            }
            finally
            {
                _bus._instrumentation.StopActivity(activity);
            }
        }

        public Task SendRawAsync(
            ReadOnlyMemory<byte> payload,
            string contentType,
            CancellationToken cancellationToken = default)
            => SendRawCoreAsync(payload, contentType, headerContributor: null, isResponse: false, cancellationToken);

        public Task SendRawAsync(
            ReadOnlyMemory<byte> payload,
            string contentType,
            IOutboundHeaderContributor? headerContributor,
            CancellationToken cancellationToken = default)
            => SendRawCoreAsync(payload, contentType, headerContributor, isResponse: false, cancellationToken);

        public Task SendRawResponseAsync(
            ReadOnlyMemory<byte> payload,
            string contentType,
            IOutboundHeaderContributor? headerContributor,
            CancellationToken cancellationToken = default)
            => SendRawCoreAsync(payload, contentType, headerContributor, isResponse: true, cancellationToken);

        private async Task SendRawCoreAsync(
            ReadOnlyMemory<byte> payload,
            string contentType,
            IOutboundHeaderContributor? headerContributor,
            bool isResponse,
            CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(contentType);
            ObjectDisposedException.ThrowIf(_bus._disposed, _bus);

            string routingKey = Address.AbsolutePath.TrimStart('/');
            IReadOnlyDictionary<string, string> headers = s_emptyHeaders;

            // queue: scheme indicates direct-to-queue delivery via the AMQP default exchange ("").
            // Set BW-Exchange="" so the transport adapter routes via the default exchange (empty
            // string) rather than falling back to DefaultExchange (which may be empty = misconfigured).
            if (Address.Scheme.Equals("queue", StringComparison.OrdinalIgnoreCase))
            {
                headers = new Dictionary<string, string> { ["BW-Exchange"] = "" };
            }
            else if (Address.Scheme.Equals("exchange", StringComparison.OrdinalIgnoreCase))
            {
                // exchange: scheme routes to a named exchange; fanout exchanges don't use routing keys.
                headers = new Dictionary<string, string> { ["BW-Exchange"] = routingKey };
                routingKey = string.Empty;
            }

            Activity? activity = _bus._instrumentation.StartPublishActivity("raw", _destination, Guid.Empty);
            try
            {
                // Only a traced raw send needs a mutable dictionary; the shared empty one is used otherwise.
                if (activity is not null)
                {
                    // s_emptyHeaders is a shared instance and must never be mutated.
                    Dictionary<string, string> traceHeaders =
                        !ReferenceEquals(headers, s_emptyHeaders) && headers is Dictionary<string, string> existing
                            ? existing
                            : new Dictionary<string, string>(headers);
                    _bus._instrumentation.InjectTraceContext(activity, traceHeaders);
                    ContributeOutboundHeaders(headerContributor, traceHeaders);
                    headers = traceHeaders;
                }

                OutboundMessage outbound = new(
                    routingKey: routingKey,
                    headers: headers,
                    body: payload,
                    contentType: contentType);

                if (_bus._outboundInterceptor is { IsCapturing: true } && _bus.TryInterceptRaw(outbound, "raw"))
                    return;

                // Same order as PublishAsync<T>; the pending +1 pairs with the -1 in ReleaseBatch.
                bool waited = await _bus.ReserveByteBudgetAsync(outbound.Body.Length, cancellationToken)
                    .ConfigureAwait(false);
                OutgoingMessage outgoing = new(outbound, isResponse);
                ValueTask<bool> write;
                try
                {
                    _bus._instrumentation.RecordPublishPending(outgoing.MetricEndpoint, +1);
                    _bus.CheckPublishHealthAlert();

                    write = _bus.WriteOutboundAsync(_channelWriter, outgoing, "raw", cancellationToken);
                }
                finally
                {
                    _bus.LeaveByteBudgetWait(waited);
                }

                if (await write.ConfigureAwait(false))
                {
                    _bus._instrumentation.RecordPublish(outgoing.MetricEndpoint, "raw", outbound.Body.Length);
                }
            }
            finally
            {
                _bus._instrumentation.StopActivity(activity);
            }
        }
    }
}
