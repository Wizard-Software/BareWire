using System.Buffers;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Globalization;
using BareWire.Abstractions;
using BareWire.Abstractions.Exceptions;
using BareWire.Abstractions.Observability;
using BareWire.Abstractions.Serialization;
using BareWire.Abstractions.Transport;
using BareWire.Transport.RabbitMQ.Internal;
using Microsoft.Extensions.Logging;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;
using RabbitMQ.Client.Exceptions;

namespace BareWire.Transport.RabbitMQ;

/// <summary>
/// RabbitMQ implementation of <see cref="IRequestClient{TRequest}"/>.
/// Creates an exclusive auto-delete response queue per client instance and correlates responses
/// back to callers via <c>CorrelationId</c> (primary) or envelope <c>requestId</c> (fallback).
/// </summary>
/// <remarks>
/// ADR-004: pending requests are bounded by <see cref="DefaultMaxPendingRequests"/>. When the limit
/// is reached <c>GetResponseAsync</c> throws <see cref="BareWireTransportException"/>.
/// </remarks>
internal sealed partial class RabbitMqRequestClient<TRequest> : IRequestClient<TRequest>, IAsyncDisposable
    where TRequest : class
{
    private const int DefaultMaxPendingRequests = 1000;
    private const string TransportName = "RabbitMQ";
    private const string MassTransitContentType = "application/vnd.masstransit+json";

    private readonly IConnection _connection;
    private readonly IMessageSerializer _serializer;
    private readonly IDeserializerResolver _deserializerResolver;
    private readonly ILogger _logger;
    private readonly TimeSpan _timeout;
    private readonly string _targetExchange;
    private readonly string _routingKey;

    // Fixed, bounded value for the "endpoint" tag of the publish metrics; never the exchange name.
    private readonly string _publishMetricsEndpoint;
    private readonly RabbitMqHeaderMapper _headerMapper;
    private readonly IBareWireInstrumentation? _instrumentation;
    private readonly Uri _connectionUri;
    private readonly string? _vhost;
    private readonly bool _strict;

    // 14.13: optional, dimensionless counter for late/duplicate responses dropped under
    // competing-responders (first-in-wins). Opt-in: created only when an external Meter is
    // supplied (null = observability OFF, no allocation on the receive path). SEC S1 (ADR-027):
    // ZERO dimensions — never a correlation-id or exchange-name tag.
    private readonly Counter<long>? _responsesDroppedAsLate;

    // ADR-004: bounded — limits concurrent in-flight requests.
    private readonly SemaphoreSlim _pendingGate;
    private readonly int _maxPending;

    // Keyed by Guid requestId for clean Guid-based correlation (avoids string allocation per lookup).
    private readonly ConcurrentDictionary<Guid, TaskCompletionSource<InboundMessage>> _pending = new();

    private IChannel? _responseChannel;
    private string? _responseQueueName;
    private bool _initialized;
    private bool _disposed;

    // D4/PERF-1: the expiration for the default timeout, computed once per client instance in InitializeAsync, so a
    // request without its own timeout does not allocate the string.
    private string? _expirationMillis;

    // Addresses computed once from the connection data + server-assigned queue name.
    // Null until InitializeAsync completes.
    private string? _responseAddress;
    private string? _destinationAddress;

    /// <summary>Gets the <c>endpoint</c> tag recorded with publish metrics (test hook).</summary>
    internal string PublishMetricsEndpoint => _publishMetricsEndpoint;

    internal RabbitMqRequestClient(
        IConnection connection,
        IMessageSerializer serializer,
        IDeserializerResolver deserializerResolver,
        ILogger logger,
        string targetExchange,
        string routingKey,
        TimeSpan timeout,
        Uri connectionUri,
        string? vhost,
        bool strict = false,
        int maxPendingRequests = DefaultMaxPendingRequests,
        RabbitMqHeaderMapper? headerMapper = null,
        Meter? meter = null,
        IBareWireInstrumentation? instrumentation = null,
        string? publishMetricsEndpoint = null)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(serializer);
        ArgumentNullException.ThrowIfNull(deserializerResolver);
        ArgumentNullException.ThrowIfNull(logger);
        ArgumentNullException.ThrowIfNull(targetExchange);
        ArgumentNullException.ThrowIfNull(routingKey);
        ArgumentNullException.ThrowIfNull(connectionUri);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxPendingRequests);

        _connection = connection;
        _serializer = serializer;
        _deserializerResolver = deserializerResolver;
        _logger = logger;
        _targetExchange = targetExchange;
        _routingKey = routingKey;
        _publishMetricsEndpoint = publishMetricsEndpoint ?? routingKey;
        _timeout = timeout;
        _connectionUri = connectionUri;
        _vhost = vhost;
        _strict = strict;
        _maxPending = maxPendingRequests;
        _pendingGate = new SemaphoreSlim(maxPendingRequests, maxPendingRequests);
        _headerMapper = headerMapper ?? new RabbitMqHeaderMapper();
        _instrumentation = instrumentation;

        // 14.13 / D-3 / D-4: opt-in counter — only when an external Meter (named "BareWire" by the
        // composition root) is supplied. The Meter is owned by the caller (Observability layer), so
        // this client does not create/dispose it — it only creates the instrument. SEC S1 (ADR-027):
        // the instrument carries NO tags; Add(1) at the call sites is dimensionless.
        _responsesDroppedAsLate = meter?.CreateCounter<long>(
            "barewire.responses.dropped_as_late",
            unit: null,
            description: "Number of late or duplicate request responses dropped under competing-responders (first-in-wins).");
    }

    /// <summary>
    /// Initializes the dedicated response channel and declares the exclusive auto-delete queue.
    /// Must be called once before the first <c>GetResponseAsync</c>.
    /// </summary>
    internal async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (_initialized)
        {
            return;
        }

        // 14.9 / C2 (SECONDARY first-in-wins mechanism): serialise consumer dispatch on the response
        // channel so deliveries are processed one-at-a-time. Set EXPLICITLY — do not rely on the
        // library/connection-factory default; a future RabbitMQ.Client release or a changed
        // IConnectionFactory.ConsumerDispatchConcurrency could silently enable concurrent dispatch
        // and introduce a parallel race on the same TCS. The PRIMARY mechanism (TrySetResult
        // idempotency below) already guarantees first-in-wins regardless of concurrency, but
        // pinning consumerDispatchConcurrency: 1 here removes the race entirely and self-documents
        // the intent. (Enforcement C2, ADR-027.)
        _responseChannel = await _connection
            .CreateChannelAsync(
                new CreateChannelOptions(
                    publisherConfirmationsEnabled: false,
                    publisherConfirmationTrackingEnabled: false,
                    consumerDispatchConcurrency: 1),
                cancellationToken)
            .ConfigureAwait(false);

        // Declare server-named exclusive auto-delete queue for responses.
        QueueDeclareOk queueOk = await _responseChannel.QueueDeclareAsync(
            queue: string.Empty,   // server assigns the name
            durable: false,
            exclusive: true,
            autoDelete: true,
            arguments: null,
            cancellationToken: cancellationToken).ConfigureAwait(false);

        _responseQueueName = queueOk.QueueName;

        // D4/PERF-1: hoist the AMQP expiration string of the default timeout — compute it once here instead of
        // allocating a new string for every request that uses the default.
        _expirationMillis = FormatExpiration(_timeout);

        // Build endpoint addresses once from the connection data.
        // These are constant per client instance and are passed into every request envelope.
        //
        // MT interop: use the amq.rabbitmq.reply-to reply-to address rather than the server-named
        // queue address (rabbitmq://host/amq.gen-xxx?temporary=true).  When MT's ConsumeContext
        // sees a responseAddress ending with "amq.rabbitmq.reply-to" it routes the reply via the
        // default AMQP exchange using the AMQP ReplyTo property (= _responseQueueName, set below
        // in SerializeAndPublishAsync) as the routing key — which delivers the response directly
        // to our exclusive reply queue.  Without this, MT declares a fanout exchange named after
        // the server-assigned queue and silently drops the response (no binding).
        _responseAddress = RabbitMqEndpointAddress.BuildReplyToAddress(_connectionUri, _vhost);

        // Destination address: use the explicit exchange when set, else fall back to the routing key.
        // This is best-effort/diagnostic — real routing uses the targetExchange + routingKey AMQP fields.
        //
        // D9 / ADR-027: under publish-style routing (Feature 14), the factory's ResolveDispatch<T>
        // sets _targetExchange to the per-type fanout exchange name ("Namespace:TypeName") and leaves
        // _routingKey empty. The fallback above therefore resolves _destinationAddress to the fanout
        // exchange URI (rabbitmq://host[/vhost]/Namespace:TypeName), matching MassTransit Publish
        // semantics — a MT responder reads destinationAddress as "where this was published to".
        // The response routing does NOT rely on this field; it uses responseAddress / AMQP ReplyTo.
        string destinationName = !string.IsNullOrEmpty(_targetExchange)
            ? _targetExchange
            : _routingKey;
        _destinationAddress = RabbitMqEndpointAddress.Build(
            _connectionUri, _vhost, destinationName, temporary: false);

        // Start consuming responses on the dedicated queue.
        var consumer = new AsyncEventingBasicConsumer(_responseChannel);
        consumer.ReceivedAsync += OnResponseReceivedAsync;

        await _responseChannel.BasicConsumeAsync(
            queue: _responseQueueName,
            autoAck: true,      // auto-ack responses — we do not need settlement on the reply queue
            consumerTag: string.Empty,
            noLocal: false,
            exclusive: false,
            arguments: null,
            consumer: consumer,
            cancellationToken: cancellationToken).ConfigureAwait(false);

        _initialized = true;

        LogResponseQueueReady(_responseQueueName);
    }

    /// <inheritdoc/>
    public Task<Response<TResponse>> GetResponseAsync<TResponse>(
        TRequest request,
        CancellationToken cancellationToken = default)
        where TResponse : class
        => GetResponseCoreAsync<TResponse>(request, _timeout, cancellationToken);

    /// <inheritdoc/>
    public Task<Response<TResponse>> GetResponseAsync<TResponse>(
        TRequest request,
        TimeSpan timeout,
        CancellationToken cancellationToken = default)
        where TResponse : class
    {
        RequestTimeoutGuard.ThrowIfInvalid(timeout);
        return GetResponseCoreAsync<TResponse>(request, timeout, cancellationToken);
    }

    private async Task<Response<TResponse>> GetResponseCoreAsync<TResponse>(
        TRequest request,
        TimeSpan timeout,
        CancellationToken cancellationToken)
        where TResponse : class
    {
        ArgumentNullException.ThrowIfNull(request);
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (!_initialized)
        {
            throw new InvalidOperationException(
                $"{nameof(RabbitMqRequestClient<TRequest>)} must be initialized via " +
                $"{nameof(InitializeAsync)} before calling {nameof(GetResponseAsync)}.");
        }

        // ADR-004: acquire a slot — throws if the pending request limit has been reached.
        bool acquired = await _pendingGate.WaitAsync(TimeSpan.Zero, cancellationToken)
            .ConfigureAwait(false);

        if (!acquired)
        {
            throw new BareWireTransportException(
                message: $"Request limit exceeded. No more than {_maxPending} " +
                         "pending requests are allowed at a time. " +
                         "Consider increasing MaxPendingRequests or reducing request rate.",
                transportName: TransportName,
                endpointAddress: null);
        }

        // Use a single Guid as requestId — the same value keys _pending, goes into the envelope
        // RequestId field, and is set as the AMQP CorrelationId for BareWire↔BareWire correlation.
        Guid requestId = Guid.NewGuid();
        var tcs = new TaskCompletionSource<InboundMessage>(
            TaskCreationOptions.RunContinuationsAsynchronously);

        _pending[requestId] = tcs;

        // Completes, without ever failing, when the publish channel of this request is gone.
        Task channelReleased = Task.CompletedTask;

        // One deadline for the whole request: opening the channel, the publisher confirm, closing the channel and
        // the wait for the response.
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);

        try
        {
            deadline.CancelAfter(timeout);

            // Create a short-lived publish channel with publisher confirms.
            Task<IChannel> opening = _connection.CreateChannelAsync(
                new CreateChannelOptions(
                    publisherConfirmationsEnabled: true,
                    publisherConfirmationTrackingEnabled: true),
                deadline.Token);

            IChannel publishChannel;
            try
            {
                // RabbitMQ.Client keeps waiting for the broker's answer (up to its ContinuationTimeout) after the
                // token is cancelled, hence the separate WaitAsync.
                publishChannel = await opening.WaitAsync(deadline.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (deadline.IsCancellationRequested)
            {
                channelReleased = ReleaseLateChannelAsync(opening);
                throw;
            }
            catch (OperationCanceledException ex)
            {
                // Nobody cancelled: this is how RabbitMQ.Client reports its own ContinuationTimeout.
                throw new BareWireTransportException(
                    message: "The broker did not open a channel for the request in time. " +
                             "It may be blocking the connection because of a memory or disk alarm.",
                    transportName: TransportName,
                    endpointAddress: null,
                    innerException: ex);
            }

            try
            {
                // ADR-003: serialize and publish in a single scope — pooled buffer stays alive
                // through the await, then returns to ArrayPool. Zero heap allocation.
                await SerializeAndPublishAsync(request, publishChannel, requestId, timeout, deadline.Token)
                    .ConfigureAwait(false);
            }
            finally
            {
                // Closing ignores the token as well, so past the deadline it goes on in the background. A failed
                // publish must stay the reported error, hence no throw from here.
                channelReleased = ReleasePublishChannelAsync(publishChannel);
                await channelReleased.WaitAsync(deadline.Token)
                    .ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            }

            InboundMessage responseMessage = await tcs.Task.WaitAsync(deadline.Token).ConfigureAwait(false);

            // Deserialize the response body using the deserializer that matches the response's
            // content-type header — honouring content-type-routed deserializers such as the
            // MassTransit envelope deserializer (issue #13), mirroring the consume path.
            TResponse deserialized = DeserializeResponse<TResponse>(responseMessage, requestId.ToString());

            bool hasMessageId = responseMessage.Headers.TryGetValue("message-id", out string? msgIdStr);
            Guid messageId = hasMessageId && Guid.TryParse(msgIdStr, out Guid parsed)
                ? parsed
                : Guid.NewGuid();

            return new Response<TResponse>(
                MessageId: messageId,
                Headers: responseMessage.Headers,
                Message: deserialized);
        }
        catch (OperationCanceledException ex) when (cancellationToken.IsCancellationRequested)
        {
            // Report the caller's token, not the internal one.
            throw new OperationCanceledException(ex.Message, ex, cancellationToken);
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested)
        {
            throw new RequestTimeoutException(
                requestType: typeof(TRequest),
                timeout: timeout,
                destinationAddress: null,
                transportName: TransportName);
        }
        finally
        {
            _pending.TryRemove(requestId, out _);
            ReleasePendingSlot(channelReleased);
        }
    }

    // ADR-004: the slot is held until the channel is gone, so requests that time out against a silent broker cannot
    // pile up more channels than the pending limit.
    private void ReleasePendingSlot(Task channelReleased)
    {
        if (channelReleased.IsCompleted)
        {
            _pendingGate.Release();
            return;
        }

        _ = channelReleased.ContinueWith(
            static (_, gate) => ((SemaphoreSlim)gate!).Release(),
            _pendingGate,
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    // Releases a channel whose open outlived its request. Never throws.
    private async Task ReleaseLateChannelAsync(Task<IChannel> opening)
    {
        IChannel channel;
        try
        {
            channel = await opening.ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // The request has already been reported as timed out or cancelled.
            LogLateChannelOpenFailed(ex);
            return;
        }

        await ReleasePublishChannelAsync(channel).ConfigureAwait(false);
    }

    // Closes and disposes a publish channel. Never throws.
    private async Task ReleasePublishChannelAsync(IChannel publishChannel)
    {
        try
        {
            await publishChannel.CloseAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            LogPublishChannelCloseError(ex);
        }

        try
        {
            await publishChannel.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            LogPublishChannelCloseError(ex);
        }
    }

    // Rounded up: a part of a millisecond would become "0", which makes the broker drop the request at once.
    private static string FormatExpiration(TimeSpan timeout) =>
        ((long)Math.Ceiling(timeout.TotalMilliseconds)).ToString(CultureInfo.InvariantCulture);

    /// <inheritdoc/>
    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;

        // Cancel all in-flight TCS so callers are not stuck waiting.
        foreach (KeyValuePair<Guid, TaskCompletionSource<InboundMessage>> entry in _pending)
        {
            entry.Value.TrySetCanceled();
        }

        _pending.Clear();

        if (_responseChannel is not null)
        {
            try
            {
                await _responseChannel.CloseAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                LogResponseChannelCloseError(ex);
            }

            await _responseChannel.DisposeAsync().ConfigureAwait(false);
            _responseChannel = null;
        }

        // _pendingGate is intentionally NOT disposed: requests still ending, and channels still closing in the
        // background, call Release() later.
    }

    /// <summary>
    /// Resolves the deserializer for the response's <c>content-type</c> header via the
    /// <see cref="IDeserializerResolver"/> and deserializes the body into <typeparamref name="TResponse"/>.
    /// Mirrors the consume path so request clients honour content-type-routed deserializers
    /// (e.g. the MassTransit envelope deserializer) rather than always using the default — issue #13.
    /// </summary>
    /// <typeparam name="TResponse">The expected response message type.</typeparam>
    /// <param name="responseMessage">The inbound response message.</param>
    /// <param name="correlationId">The correlation id, used for diagnostics on failure.</param>
    /// <returns>The deserialized response.</returns>
    /// <exception cref="BareWireTransportException">Thrown when the body cannot be deserialized.</exception>
    internal TResponse DeserializeResponse<TResponse>(InboundMessage responseMessage, string correlationId)
        where TResponse : class
    {
        responseMessage.Headers.TryGetValue("content-type", out string? contentType);
        IMessageDeserializer deserializer = _deserializerResolver.Resolve(contentType);

        TResponse? deserialized = deserializer.Deserialize<TResponse>(responseMessage.Body);

        if (deserialized is null)
        {
            throw new BareWireTransportException(
                message: $"Failed to deserialize response of type '{typeof(TResponse).Name}' " +
                         $"for correlationId '{correlationId}'.",
                transportName: TransportName,
                endpointAddress: null);
        }

        return deserialized;
    }

    /// <summary>
    /// Attempts to resolve a pending <see cref="TaskCompletionSource{T}"/> for an incoming response,
    /// implementing two-stage correlation:
    /// <list type="number">
    ///   <item>Primary: AMQP <c>CorrelationId</c> → parse to <see cref="Guid"/> → look up <c>_pending</c>.</item>
    ///   <item>
    ///     Fallback (only when primary fails and <paramref name="contentType"/> is
    ///     <c>application/vnd.masstransit+json</c>): resolve the deserializer; if it implements
    ///     <see cref="IResponseEnvelopeReader"/>, extract <c>requestId</c> from the envelope and verify
    ///     it exists in <c>_pending</c> — SEC-2: never fabricate an entry from the body.
    ///   </item>
    /// </list>
    /// Exposed as <c>internal</c> so unit tests can exercise correlation logic without a real broker.
    /// </summary>
    /// <param name="amqpCorrelationId">The AMQP <c>CorrelationId</c> property, or <see langword="null"/>.</param>
    /// <param name="contentType">The <c>content-type</c> header of the response, or <see langword="null"/>.</param>
    /// <param name="body">The raw response body (zero-copy).</param>
    /// <param name="tcs">
    /// When this method returns <see langword="true"/>, contains the matched pending TCS.
    /// Otherwise <see langword="null"/>.
    /// </param>
    /// <returns>
    /// <see langword="true"/> if a pending TCS was found and should be completed; otherwise
    /// <see langword="false"/> (caller should discard the message).
    /// </returns>
    internal bool TryResolvePending(
        string? amqpCorrelationId,
        string? contentType,
        ReadOnlySequence<byte> body,
        out TaskCompletionSource<InboundMessage>? tcs)
    {
        // Stage 1 — Primary: AMQP CorrelationId (BareWire↔BareWire and any transport that echoes it).
        // amqpCorrelationParsed records a real correlated response (Guid-shaped CorrelationId) so the
        // raw competing-responders miss can be counted below (D-2) without re-parsing.
        bool amqpCorrelationParsed = false;

        if (!string.IsNullOrEmpty(amqpCorrelationId) && Guid.TryParse(amqpCorrelationId, out Guid amqpGuid))
        {
            amqpCorrelationParsed = true;

            if (_pending.TryGetValue(amqpGuid, out tcs))
            {
                return true;
            }
        }

        // Stage 2 — Fallback: envelope requestId (MassTransit response path).
        // Only triggered when: AMQP correlation is absent/unknown AND content-type is MT JSON.
        if (string.Equals(contentType, MassTransitContentType, StringComparison.OrdinalIgnoreCase))
        {
            IMessageDeserializer deserializer = _deserializerResolver.Resolve(contentType);

            if (deserializer is IResponseEnvelopeReader envelopeReader
                && envelopeReader.TryReadRequestId(body, out Guid envelopeRequestId))
            {
                // SEC-2: only look up — never create — an entry from the body-supplied requestId.
                if (_pending.TryGetValue(envelopeRequestId, out tcs))
                {
                    return true;
                }

                // Body supplied a requestId that we never registered — discard.
                // D7 (competing-responders): a late/duplicate MT response is expected, not an error —
                // log at Debug (no warn-spam) and count it (D-2). SEC S1: dimensionless, no id in the log.
                LogUnknownCorrelationId();
                _responsesDroppedAsLate?.Add(1);
                tcs = null;
                return false;
            }
        }

        // D-2 (ADR-027 D8(a)): the canonical raw BareWire↔BareWire competing-responders miss reaches
        // here. The AMQP CorrelationId parsed to a Guid but no _pending entry exists — a late/duplicate
        // raw response after the winner removed the entry. Count it (dimensionless) so the metric
        // observes the primary scenario; this path was already silent (no warn-spam), so no log is added.
        if (amqpCorrelationParsed)
        {
            _responsesDroppedAsLate?.Add(1);
        }

        tcs = null;
        return false;
    }

    /// <summary>
    /// Seeds a pending entry directly into <c>_pending</c> for unit tests that need to exercise
    /// correlation logic without a running broker or a full <c>GetResponseAsync</c>
    /// call. Must only be called from test code (internal visibility via <c>InternalsVisibleTo</c>).
    /// </summary>
    internal void SeedPendingForTest(Guid requestId, TaskCompletionSource<InboundMessage> tcs)
        => _pending[requestId] = tcs;

    private Task OnResponseReceivedAsync(object sender, BasicDeliverEventArgs args)
    {
        // CRITICAL: copy body bytes before any async resolution — RabbitMQ.Client frees the memory
        // after the handler returns and we may need the bytes in TryResolvePending's fallback path.
        byte[] bodyCopy = args.Body.ToArray();
        ReadOnlySequence<byte> bodySequence = bodyCopy.Length == 0
            ? ReadOnlySequence<byte>.Empty
            : new ReadOnlySequence<byte>(bodyCopy);

        string? amqpCorrelationId = args.BasicProperties.CorrelationId;

        Dictionary<string, string> headers = _headerMapper.MapInbound(args.BasicProperties);
        headers.TryGetValue("content-type", out string? contentType);

        if (!TryResolvePending(amqpCorrelationId, contentType, bodySequence, out TaskCompletionSource<InboundMessage>? tcs))
        {
            // TryResolvePending already logs specifics for the fallback discard path.
            // Log the primary-path failures here (missing / unknown AMQP correlation without MT fallback).
            if (string.IsNullOrEmpty(amqpCorrelationId)
                && !string.Equals(contentType, MassTransitContentType, StringComparison.OrdinalIgnoreCase))
            {
                LogMissingCorrelationId();
            }

            return Task.CompletedTask;
        }

        string messageId = headers.TryGetValue("message-id", out string? mappedId) && !string.IsNullOrEmpty(mappedId)
            ? mappedId
            : Guid.NewGuid().ToString();

        var inbound = new InboundMessage(
            messageId: messageId,
            headers: headers,
            body: bodySequence,
            deliveryTag: args.DeliveryTag);

        // 14.9 / PRIMARY first-in-wins mechanism: the first responder wins. A second (or subsequent)
        // TrySetResult on an already-completed TCS returns false and is a no-op — race-tolerant with
        // a duplicate that read _pending before the entry was removed in GetResponseAsync's finally
        // block. The ignored return value is intentional (idempotency), not a bug.
        tcs!.TrySetResult(inbound);

        return Task.CompletedTask;
    }

    // ADR-003: serialize into a pooled buffer and publish in a single scope so the rented buffer
    // stays alive through the await. RabbitMQ.Client 7.x copies body bytes synchronously into its
    // own frame buffer (Framing.SerializeToFrames) before the async I/O — so after BasicPublishAsync
    // completes, the rented buffer is safe to return to the pool. Zero heap allocation per request.
    private async ValueTask SerializeAndPublishAsync(
        TRequest request,
        IChannel publishChannel,
        Guid requestId,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        byte[] rentedBuffer;
        int length;

        using (var writer = new SimplePooledWriter(initialCapacity: 4096))
        {
            // Build per-request envelope context. Addresses are already cached in InitializeAsync; only
            // ExpirationTime varies per request (absolute deadline).
            if (_serializer is IRequestEnvelopeSerializer envSerializer)
            {
                var ctx = new RequestEnvelopeContext(
                    ResponseAddress: _responseAddress,
                    DestinationAddress: _destinationAddress,
                    FaultAddress: _responseAddress,  // faults come back to the response queue
                    RequestId: requestId,
                    CorrelationId: requestId,         // same Guid for both — BareWire↔BareWire echoes CorrelationId
                    ExpirationTime: DateTimeOffset.UtcNow + timeout);

                envSerializer.Serialize(request, in ctx, writer);
            }
            else
            {
                _serializer.Serialize(request, writer);
            }

            (rentedBuffer, length) = writer.DetachBuffer();
        }

        // Started inside the try so the finally below disposes it even when building headers or publishing throws.
        Activity? activity = null;
        try
        {
            // The message id tag is Guid.Empty on purpose: requestId is the AMQP CorrelationId and must not
            // leak into telemetry.
            activity = _instrumentation?.StartPublishActivity(typeof(TRequest).Name, _targetExchange, Guid.Empty);

            var props = new BasicProperties
            {
                // AMQP CorrelationId set to requestId.ToString() so BareWire↔BareWire
                // responders can echo it back for the primary correlation path.
                CorrelationId = requestId.ToString(),
                ReplyTo = _responseQueueName,
                ContentType = _serializer.ContentType,
                // D4/PERF-1: no allocation for the default timeout, see _expirationMillis.
                Expiration = timeout == _timeout ? _expirationMillis : FormatExpiration(timeout),
            };

            // Trace headers exist only for a traced request; an untraced request leaves props.Headers null.
            // They go through the header mapper so IgnoreUnmappedHeaders and the reserved-prefix rules apply
            // exactly as on the publish path.
            if (activity is not null)
            {
                Dictionary<string, string> traceHeaders = [];
                _instrumentation!.InjectTraceContext(activity, traceHeaders);
                if (_serializer is IOutboundHeaderContributor contributor)
                    contributor.ContributeHeaders(traceHeaders);

                Dictionary<string, object?> mapped = _headerMapper.MapOutbound(traceHeaders).Headers;
                if (mapped.Count > 0)
                    props.Headers = mapped;
            }

            await publishChannel.BasicPublishAsync<BasicProperties>(
                exchange: _targetExchange,
                routingKey: _routingKey,
                mandatory: _strict,
                basicProperties: props,
                body: new ReadOnlyMemory<byte>(rentedBuffer, 0, length),
                cancellationToken: cancellationToken).ConfigureAwait(false);

            // Confirmed publish only: a returned (unroutable) publish throws above and is not counted.
            RecordRequestPublished(_publishMetricsEndpoint, length);
        }
        catch (PublishException ex) when (ex.IsReturn)
        {
            // Strict opt-in (14.10, ADR-027 D3): broker returned the message — no responder queue
            // is bound to the fanout exchange. SEC S1: message contains only the exchange name,
            // never correlation-id, body, or headers.
            throw new BareWireTransportException(
                message: $"Publish-style request returned: no responder is bound to exchange '{_targetExchange}'.",
                transportName: TransportName,
                endpointAddress: null,
                innerException: ex);
        }
        finally
        {
            StopActivity(activity);
            ArrayPool<byte>.Shared.Return(rentedBuffer);
        }
    }

    // The request is already sent: failing metrics must not fail it while the responder is handling it.
    private void RecordRequestPublished(string endpoint, int bodyLength)
    {
        try
        {
            _instrumentation?.RecordPublish(endpoint, typeof(TRequest).Name, bodyLength);
        }
        catch (Exception ex)
        {
            LogTelemetryFailed(ex.GetType().Name);
        }
    }

    private void StopActivity(Activity? activity)
    {
        try
        {
            activity?.Dispose();
        }
        catch (Exception ex)
        {
            LogTelemetryFailed(ex.GetType().Name);
        }
    }

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "Recording telemetry of a request failed with {ExceptionType}; the request is not affected.")]
    private partial void LogTelemetryFailed(string exceptionType);

    [LoggerMessage(Level = LogLevel.Information,
        Message = "RabbitMQ request client response queue ready: '{QueueName}'.")]
    private partial void LogResponseQueueReady(string queueName);

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "Received response without CorrelationId on request client response queue. Message discarded.")]
    private partial void LogMissingCorrelationId();

    // 14.13 / D-1: demoted Warning → Debug — under competing-responders a late/duplicate response is an
    // expected, frequent, NON-error case (ADR-027 D7), so Warning would be warn-spam. The correlation-id
    // is intentionally NOT in the message: ADR-027 D7(a) forbids it "as a dimension or in the log".
    [LoggerMessage(Level = LogLevel.Debug,
        Message = "Received response with unknown CorrelationId. Message discarded (may have timed out).")]
    private partial void LogUnknownCorrelationId();

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "Exception while closing request client publish channel.")]
    private partial void LogPublishChannelCloseError(Exception ex);

    [LoggerMessage(Level = LogLevel.Debug,
        Message = "Opening the publish channel of a request that had already timed out or been cancelled failed.")]
    private partial void LogLateChannelOpenFailed(Exception ex);

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "Exception while closing request client response channel during dispose.")]
    private partial void LogResponseChannelCloseError(Exception ex);

    /// <summary>
    /// Minimal ADR-003-compliant <see cref="IBufferWriter{T}"/> backed by <see cref="ArrayPool{T}.Shared"/>.
    /// Scoped to serialization of a single request message.
    /// </summary>
    private sealed class SimplePooledWriter : IBufferWriter<byte>, IDisposable
    {
        private byte[] _buffer;
        private int _position;

        internal SimplePooledWriter(int initialCapacity)
        {
            _buffer = ArrayPool<byte>.Shared.Rent(initialCapacity);
        }

        internal ReadOnlyMemory<byte> WrittenMemory => _buffer.AsMemory(0, _position);

        public void Advance(int count)
        {
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(count);

            if (count > _buffer.Length - _position)
            {
                throw new ArgumentOutOfRangeException(nameof(count), "Cannot advance past end of buffer.");
            }

            _position += count;
        }

        public Memory<byte> GetMemory(int sizeHint = 0)
        {
            EnsureCapacity(sizeHint);
            return _buffer.AsMemory(_position);
        }

        public Span<byte> GetSpan(int sizeHint = 0)
        {
            EnsureCapacity(sizeHint);
            return _buffer.AsSpan(_position);
        }

        /// <summary>
        /// Detaches the rented buffer, transferring ownership to the caller.
        /// After this call, <see cref="Dispose"/> will not return the buffer to the pool.
        /// The caller must return it via <see cref="ArrayPool{T}.Shared"/>.
        /// </summary>
        internal (byte[] Buffer, int Length) DetachBuffer()
        {
            byte[] buf = _buffer;
            int len = _position;
            _buffer = null!;
            _position = 0;
            return (buf, len);
        }

        public void Dispose()
        {
            if (_buffer is not null)
            {
                ArrayPool<byte>.Shared.Return(_buffer);
                _buffer = null!;
            }
        }

        private void EnsureCapacity(int sizeHint)
        {
            int needed = sizeHint <= 0 ? 1 : sizeHint;
            int available = _buffer.Length - _position;

            if (available >= needed)
            {
                return;
            }

            int minimumSize = Math.Max(_buffer.Length * 2, _position + needed);
            byte[] newBuffer = ArrayPool<byte>.Shared.Rent(minimumSize);
            Buffer.BlockCopy(_buffer, 0, newBuffer, 0, _position);
            ArrayPool<byte>.Shared.Return(_buffer);
            _buffer = newBuffer;
        }
    }
}
