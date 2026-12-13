using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Threading.Channels;
using BareWire.Abstractions;
using BareWire.Abstractions.Configuration;
using BareWire.Abstractions.Exceptions;
using BareWire.Abstractions.Observability;
using BareWire.Abstractions.Pipeline;
using BareWire.Abstractions.Saga;
using BareWire.Abstractions.Serialization;
using BareWire.Abstractions.Transport;
using BareWire.DelayedRedelivery;
using BareWire.FlowControl;
using BareWire.Pipeline;
using BareWire.Pipeline.Retry;
using BareWire.Routing;
using BareWire.Serialization;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace BareWire.Bus;

/// <summary>
/// Runs a background consume loop for a single receive endpoint.
/// Reads messages from the transport via <see cref="ITransportAdapter.ConsumeAsync"/>,
/// deserializes each message, dispatches to the matching consumer, and settles (ACK/NACK).
/// </summary>
internal sealed partial class ReceiveEndpointRunner
{
    private readonly EndpointBinding _binding;
    private readonly ITransportAdapter _adapter;
    private readonly IConsumerChannelManager? _channelManager;
    private readonly IDeserializerResolver _deserializerResolver;
    private readonly IPublishEndpoint _publishEndpoint;
    private readonly ISendEndpointProvider _sendEndpointProvider;
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly FlowController _flowController;
    private readonly GuardedInstrumentation _instrumentation;

    // True once the stop has closed the bus under a running handler. Its publishes then fail through no fault of the
    // message.
    private readonly Func<bool> _isBusClosed;
    private readonly ILogger _logger;
    private readonly TimeProvider _timeProvider;
    private readonly ConsumerInvokerFactory.InvokerDelegate[] _invokers;
    private readonly string[] _consumerMessageTypeNames;
    private readonly ConsumerInvokerFactory.RawInvokerDelegate[] _rawInvokers;
    private readonly ISagaMessageDispatcher[] _sagaDispatchers;
    private readonly MiddlewareChain _staticChain;
    private readonly bool _hasDiMiddleware;

    // Middleware registered through IBusConfigurator.AddMiddleware<T>(): singletons resolved once by the bus.
    // Pipeline order per message (outermost first):
    //   configured middleware (registration order) -> scoped DI middleware -> static chain (Retry -> DLQ, or the
    //   delayed redelivery variant) -> terminator.
    // Configured middleware is outermost so it runs once per message, not once per retry attempt, and sees the
    // message before any DI middleware (e.g. the transactional outbox scope) opens. The composed delegate chain is
    // built once per TerminatorState (see TerminatorState.ConfiguredPipeline), so it costs nothing per message.
    private readonly IMessageMiddleware[] _configuredMiddleware;

    // ── Delayed redelivery (second-level retry) ──────────────────────────────────
    // Null on an endpoint without the feature (no policy, or a policy with zero levels): such an endpoint builds
    // its chains and runs its settlement exactly as before and never touches anything below.
    private readonly DelayedRedeliveryStage? _delayedRedeliveryStage;

    // Stage-active runners only: a per-runner terminator state for the sequential path. The [ThreadStatic] instance
    // is shared by every runner on a thread, and the stage's StageContext/StageFailure outlive an await, so another
    // runner resuming on the same thread would overwrite them. Null for stage-less runners (they keep the pool).
    private readonly TerminatorState? _sequentialStageState;

    // Chain for a redelivered copy that runs a single in-process attempt: no endpoint retry. Only set together
    // with _delayedRedeliveryStage.
    private readonly MiddlewareChain? _singleAttemptChain;

    // One immutable boxed 'true' shared by every Items key the stage writes: zero boxing per message. It is an
    // immutable object, not mutable state; readers only test 'is true'.
    private static readonly object s_boxedTrue = true;

    // ── Consume-time routing-key dispatch (ADR-030) ──────────────────────────────
    // Stateless, zero-alloc matcher — a single shared instance is safe because the matcher holds no
    // per-delivery state (IsMatch/CompareSpecificity operate only on pre-compiled inputs). Immutable,
    // so it does not violate the "no static mutable state" rule. Typed as the concrete
    // TopicPatternMatcher (not the ITopicMatcher seam) so the hot-path calls devirtualize (CA1859);
    // the ITopicMatcher abstraction still exists for testability and future per-transport strategy.
    private static readonly TopicPatternMatcher s_topicMatcher = new();

    // Per-consumer compiled topic patterns, indexed 1:1 with _invokers / _binding.Consumers.
    // An empty inner array means the consumer is a catch-all (selected by message type alone, D8).
    private readonly CompiledTopicPattern[][] _consumerPatterns;

    // Per-consumer AcceptUntyped opt-in, indexed 1:1 with _invokers. Part of the _hasAnyRoutingKeys
    // guard now; the type-less dispatch layer (a later task) uses it for candidacy.
    private readonly bool[] _consumerAcceptUntyped;

    // Guard (ADR-FIX-2): true when ANY consumer declares >=1 routing-key pattern OR AcceptUntyped().
    // When false, DispatchMessageAsync takes the bit-identical pre-ADR-030 legacy path, so endpoints
    // without any routing keys behave exactly as before (per-delivery cost unchanged). The name keeps
    // the task vocabulary, but the flag also accounts for AcceptUntyped() per ADR-FIX-2.
    private readonly bool _hasAnyRoutingKeys;

    // O(1) early-out for the type-less dispatch path (layer 3, 17.9): true when ANY consumer has
    // AcceptUntyped()==true. Mirrors _hasAnyRoutingKeys; computed once at startup so SelectUntypedAsync
    // short-circuits without scanning _invokers[] on every type-less delivery when no consumer opted in.
    private readonly bool _hasAnyAcceptUntyped;

    // Per-consumer MassTransit envelope opt-in, indexed 1:1 with _invokers (task 18.5, D4 precedence).
    // Default OFF — the no-opt-in path is bit-identical to pre-18.5: _hasAnyMtEnvelope == false causes
    // ResolverFor(i) to return _deserializerResolver unchanged, with no allocation.
    private readonly bool[] _consumerUseMtEnvelope;

    // Per-consumer retry middleware (null entry = consumer has no ConfigureRetry policy), indexed 1:1
    // with _invokers, and one prebuilt terminator per policy-bearing consumer.
    private readonly RetryMiddleware?[] _consumerRetry;
    private readonly NextMiddleware?[] _consumerRetryTerminators;
    private readonly bool _hasAnyConsumerRetry;
    private readonly bool _hasAnyMtEnvelope;

    // Built once in ctor when _hasAnyMtEnvelope is true; wraps the MT deserializer so ResolverFor(i)
    // returns a resolver that always resolves to MT regardless of the delivery content-type header
    // (per-consumer shadows per-endpoint and global ContentTypeDeserializerRouter — D4 precedence).
    private readonly SingleDeserializerResolver? _mtResolver;

    /// <summary>
    /// Initializes a new <see cref="ReceiveEndpointRunner"/> for the given endpoint binding.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The <c>massTransitEnvelopeDeserializer</c> parameter is non-null only when at least one
    /// consumer on this endpoint has <c>UseMassTransitEnvelope = true</c>. It is resolved from
    /// the GLOBAL deserializer chain by <c>BareWireBusControl.StartAsync</c> so that per-consumer
    /// selection shadows the per-endpoint override.
    /// </para>
    /// <para>
    /// <b>Deserializer precedence (D4):</b>
    /// <list type="bullet">
    ///   <item><description>
    ///     <b>per-consumer</b> (highest): when <c>UseMassTransitEnvelope = true</c>,
    ///     <see cref="ResolverFor"/> returns <c>_mtResolver</c> — content-type is ignored and the
    ///     MT deserializer is always used.
    ///   </description></item>
    ///   <item><description>
    ///     <b>per-endpoint</b>: non-marked consumers use the supplied <c>deserializerResolver</c>
    ///     (which may already be a <see cref="SingleDeserializerResolver"/> wrapping a per-endpoint
    ///     override).
    ///   </description></item>
    ///   <item><description>
    ///     <b>global</b>: when neither override is active, <c>deserializerResolver</c>
    ///     is the global <see cref="IDeserializerResolver"/> (e.g. <c>ContentTypeDeserializerRouter</c>).
    ///   </description></item>
    /// </list>
    /// </para>
    /// <para>
    /// <b>Format-mismatch settlement:</b> when a consumer marked <c>UseMassTransitEnvelope</c>
    /// receives a raw (non-envelope) payload, the MT deserializer returns <see langword="null"/> →
    /// <see cref="Abstractions.Exceptions.UnknownPayloadException"/> is thrown from the invoker.
    /// Settlement depends on the dispatch path:
    /// <list type="bullet">
    ///   <item><description>
    ///     <b>Typed-header fast path</b> (<c>BW-MessageType</c> present) and <b>pattern layers 1/2</b>
    ///     — no local catch → exception propagates to the outer catch in
    ///     <see cref="ProcessMessageAsync"/> → <b>Nack</b>.
    ///   </description></item>
    ///   <item><description>
    ///     <b>Legacy-fallback</b> (no <c>BW-MessageType</c>, sequential deserialize loop) and
    ///     <b>untyped layer 3</b> — exception caught locally → consumer not dispatched → falls
    ///     through to layer 4 → <b>Reject</b>.
    ///   </description></item>
    /// </list>
    /// In both cases the trust-boundary invariant is upheld: no silent mis-dispatch.
    /// </para>
    /// <para>
    /// <b>Residual:</b> a raw payload that coincidentally carries a top-level <c>message</c>
    /// property may parse as an MT envelope. Shape validation is <c>SchemaValidationMiddleware</c>
    /// (out of 18.5 scope).
    /// </para>
    /// </remarks>
    internal ReceiveEndpointRunner(
        EndpointBinding binding,
        ITransportAdapter adapter,
        IDeserializerResolver deserializerResolver,
        IPublishEndpoint publishEndpoint,
        ISendEndpointProvider sendEndpointProvider,
        IServiceScopeFactory scopeFactory,
        FlowController flowController,
        IBareWireInstrumentation instrumentation,
        ILogger logger,
        IReadOnlyList<ISagaMessageDispatcher>? sagaDispatchers = null,
        ILoggerFactory? loggerFactory = null,
        IMessageDeserializer? massTransitEnvelopeDeserializer = null,
        TimeProvider? timeProvider = null,
        DelayedRedeliveryPolicy? delayedRedeliveryPolicy = null,
        IReadOnlyList<IMessageMiddleware>? configuredMiddleware = null,
        Func<bool>? isBusClosed = null)
    {
        _isBusClosed = isBusClosed ?? (static () => false);
        _configuredMiddleware = configuredMiddleware is { Count: > 0 } ? [.. configuredMiddleware] : [];
        _timeProvider = timeProvider ?? TimeProvider.System;
        _binding = binding;
        _adapter = adapter;
        _channelManager = adapter as IConsumerChannelManager;
        _deserializerResolver = deserializerResolver;
        _publishEndpoint = publishEndpoint;
        _sendEndpointProvider = sendEndpointProvider;
        _scopeFactory = scopeFactory;
        _flowController = flowController;

        // Both call code the runner does not control; an exception of theirs must not change the settlement of a
        // message or end the consume loop.
        _logger = new NonThrowingLogger(logger);
        _instrumentation = new GuardedInstrumentation(instrumentation, _logger);

        // Build typed invokers once at startup — no reflection in the hot path.
        _invokers = binding.Consumers
            .Select(c => ConsumerInvokerFactory.Create(c.ConsumerType, c.MessageType))
            .ToArray();

        // Pre-compute message type names for header-based routing — zero allocations in hot path.
        // Mirrors SagaMessageDispatcher pattern (see SagaMessageDispatcher._eventTypeNames).
        _consumerMessageTypeNames = binding.Consumers
            .Select(c => c.MessageType.Name)
            .ToArray();

        // Pre-compile per-consumer topic patterns once at Build()-time (allocation allowed here;
        // the hot path stays zero-alloc). Indexed 1:1 with _invokers / binding.Consumers. A consumer
        // with no routing keys gets an empty array and is treated as a catch-all (D8).
        _consumerPatterns = binding.Consumers
            .Select(c => c.RoutingKeys is { Count: > 0 } keys
                ? keys.Select(s_topicMatcher.Compile).ToArray()
                : Array.Empty<CompiledTopicPattern>())
            .ToArray();

        _consumerAcceptUntyped = binding.Consumers
            .Select(c => c.AcceptUntyped)
            .ToArray();

        // PERF-1: O(1) early-out for SelectUntypedAsync — computed once at startup, mirrors _hasAnyRoutingKeys.
        _hasAnyAcceptUntyped = Array.Exists(_consumerAcceptUntyped, static x => x);

        // Guard (ADR-FIX-2): the new pattern-aware dispatch path activates only when at least one
        // consumer declares routing-key patterns or opts into untyped delivery; otherwise the
        // bit-identical legacy path runs.
        _hasAnyRoutingKeys =
            Array.Exists(_consumerPatterns, static p => p.Length > 0)
            || Array.Exists(_consumerAcceptUntyped, static x => x);

        // Per-consumer MT envelope opt-in arrays (task 18.5, D4). Mirror _consumerAcceptUntyped pattern.
        // Built once; PERF: _hasAnyMtEnvelope == false short-circuits ResolverFor(i) to the shared
        // _deserializerResolver reference with no allocation — bit-identical to the pre-18.5 path.
        _consumerUseMtEnvelope = binding.Consumers
            .Select(c => c.UseMassTransitEnvelope)
            .ToArray();
        _hasAnyMtEnvelope = Array.Exists(_consumerUseMtEnvelope, static x => x);
        _mtResolver = _hasAnyMtEnvelope
            ? new SingleDeserializerResolver(massTransitEnvelopeDeserializer!)
            : null;

        // Build raw invokers once at startup — no reflection in the hot path.
        _rawInvokers = binding.RawConsumers
            .Select(ConsumerInvokerFactory.CreateRaw)
            .ToArray();

        // Wire saga dispatchers for the saga types registered on this endpoint.
        // sagaDispatchers contains ALL registered saga dispatchers; filter to those whose
        // StateMachineType is listed in binding.SagaTypes.
        if (sagaDispatchers is not null && binding.SagaTypes.Count > 0)
        {
            HashSet<Type> sagaTypeSet = [.. binding.SagaTypes];
            _sagaDispatchers = sagaDispatchers
                .Where(d => sagaTypeSet.Contains(d.StateMachineType))
                .ToArray();
        }
        else
        {
            _sagaDispatchers = [];
        }

        // Build retry/DLQ middleware chain (task 8.12).
        List<IMessageMiddleware> middlewares = [];

        loggerFactory ??= Microsoft.Extensions.Logging.Abstractions.NullLoggerFactory.Instance;
        NonThrowingLogger<RetryMiddleware> retryLogger = new(loggerFactory.CreateLogger<RetryMiddleware>());

        // Per-consumer retry: a consumer's own policy (ConfigureRetry) REPLACES the endpoint-level
        // RetryCount/RetryInterval for that consumer. A null entry means "no consumer policy" and the
        // endpoint retry (if any) applies. Raw consumers and sagas have no ConfigureRetry and keep the
        // endpoint retry. Built once at startup; one prebuilt terminator per consumer (no per-message closure).
        _consumerRetry = binding.Consumers
            .Select(c => RetryPolicyMaterializer.Materialize(c.ConfigureRetry) is { } policy
                ? new RetryMiddleware(policy, retryLogger, _instrumentation, c.MessageType.Name)
                : null)
            .ToArray();
        _hasAnyConsumerRetry = Array.Exists(_consumerRetry, static r => r is not null);
        _consumerRetryTerminators = new NextMiddleware?[_consumerRetry.Length];
        for (int consumerIndex = 0; consumerIndex < _consumerRetry.Length; consumerIndex++)
        {
            if (_consumerRetry[consumerIndex] is not null)
            {
                int index = consumerIndex;
                _consumerRetryTerminators[consumerIndex] = context => InvokeConsumerAttemptAsync(index, context);
            }
        }

        if (binding.RetryCount > 0)
        {
            IntervalRetryPolicy retryPolicy = new(
                maxRetries: binding.RetryCount,
                interval: binding.RetryInterval,
                handledExceptions: [],
                ignoredExceptions: []);
            // Precompiled message_type tag (zero per-message cost): single-consumer endpoint uses its
            // message type name; multi-consumer / raw-only endpoints fall back to "unknown".
            string retryMessageTypeTag = _consumerMessageTypeNames.Length == 1
                ? _consumerMessageTypeNames[0]
                : "unknown";
            middlewares.Add(new RetryMiddleware(retryPolicy, retryLogger, _instrumentation, retryMessageTypeTag));
        }

        if (delayedRedeliveryPolicy is { LevelCount: > 0 })
        {
            // Delayed redelivery endpoint: the stage owns the dead-letter log and callback after the pipeline has
            // failed, so DeadLetterMiddleware is not part of the chain at all (one DLQ log per message, written by
            // the stage). A redelivered copy that runs a single attempt skips the endpoint retry as well.
            _delayedRedeliveryStage = CreateDelayedRedeliveryStage(delayedRedeliveryPolicy, instrumentation);
            _singleAttemptChain = new MiddlewareChain([]);
            _staticChain = new MiddlewareChain(middlewares);
        }
        else
        {
            // DeadLetterMiddleware logs the error; re-throws so ReceiveEndpointRunner NACKs.
            middlewares.Add(new DeadLetterMiddleware(
                onDeadLetter: static (_, _) => Task.CompletedTask,
                new NonThrowingLogger<DeadLetterMiddleware>(loggerFactory.CreateLogger<DeadLetterMiddleware>()),
                _isBusClosed));

            _staticChain = new MiddlewareChain(middlewares);
        }

        // A runner whose stage or configured middleware needs per-runner state owns its sequential terminator state;
        // otherwise the [ThreadStatic] pool is used. See _sequentialStageState.
        if (_delayedRedeliveryStage is not null || _configuredMiddleware.Length > 0)
        {
            _sequentialStageState = new TerminatorState();
        }

        // Probe once at startup to avoid per-message GetServices + ToArray allocation
        // when no DI middleware is registered (the common case).
        using (var probe = scopeFactory.CreateScope())
        {
            _hasDiMiddleware = probe.ServiceProvider.GetServices<IMessageMiddleware>().Any();
        }
    }

    /// <summary>Gets the delayed redelivery stage, or <see langword="null"/> when the endpoint has none.</summary>
    internal DelayedRedeliveryStage? Stage => _delayedRedeliveryStage;

    /// <summary>
    /// Builds the delayed redelivery stage for an active policy, after checking that the transport can carry it.
    /// Startup validation rejects the same configurations earlier; this is the programmer-error guard.
    /// </summary>
    /// <remarks>
    /// The dead-letter callback is a no-op today. The consume context it receives belongs to a dependency-injection
    /// scope that is already disposed when the stage runs, so a future callback must not resolve scoped services.
    /// The <see cref="IDelayedRedeliveryTransport.MaxDelay"/> property is read only after the interface and the
    /// capability flag are confirmed, because an adapter that does not support the feature may throw from it.
    /// </remarks>
    private DelayedRedeliveryStage CreateDelayedRedeliveryStage(
        DelayedRedeliveryPolicy policy, IBareWireInstrumentation instrumentation)
    {
        if (_adapter is not IDelayedRedeliveryTransport transport)
        {
            throw new ArgumentException(
                $"Endpoint '{_binding.EndpointName}' enables delayed redelivery, but the transport adapter does not " +
                $"implement {nameof(IDelayedRedeliveryTransport)}.",
                nameof(policy));
        }

        if (!_adapter.Capabilities.HasFlag(TransportCapabilities.DelayedRedelivery))
        {
            throw new ArgumentException(
                $"Endpoint '{_binding.EndpointName}' enables delayed redelivery, but the transport adapter does not " +
                $"advertise {nameof(TransportCapabilities.DelayedRedelivery)}.",
                nameof(policy));
        }

        TimeSpan longestInterval = TimeSpan.Zero;
        foreach (TimeSpan interval in policy.Intervals)
        {
            if (interval > longestInterval)
            {
                longestInterval = interval;
            }
        }

        if (longestInterval > transport.MaxDelay)
        {
            throw new ArgumentException(
                $"Endpoint '{_binding.EndpointName}' enables delayed redelivery with an interval that exceeds the " +
                "longest delay the transport can apply.",
                nameof(policy));
        }

        return new DelayedRedeliveryStage(
            policy,
            transport,
            _binding.EndpointName,
            onDeadLetter: static (_, _) => Task.CompletedTask,
            _logger,
            _timeProvider,
            instrumentation); // unguarded: the stage catches and logs each failure with the ids of its message
    }

    internal async Task RunAsync(CancellationToken cancellationToken)
    {
        FlowControlOptions flowControl = new()
        {
            MaxInFlightMessages = _binding.PrefetchCount,
        };

        CreditManager creditManager = _flowController.GetOrCreateManager(
            _binding.EndpointName, flowControl);

        // A message keeps its credit until it is settled. An ordered lane can need longer than a transport would wait
        // for a settlement after the stop, so the transport is told that the lane still works.
        flowControl.IsCallerProcessing = () => creditManager.InflightCount > 0;

        LogEndpointStarting(
            _binding.EndpointName,
            _binding.Consumers.Count + _binding.RawConsumers.Count + _sagaDispatchers.Length);

        // Captures the BW-ConsumerChannelId from the first message in the stream.
        // Used to release the consumer channel via IConsumerChannelManager after all
        // in-flight settlements are complete (normal cleanup path post-ConsumeAsync).
        string? consumerChannelId = null;

        // Per-key ordering (ADR-026): OFF by default. When _binding.Ordering is null the pump stays
        // strictly sequential and the [ThreadStatic] terminator pooling is used unchanged (byte-for-byte
        // identical to pre-per-key-ordering behavior). When non-null, ConcurrentMessageLimit becomes
        // load-bearing (C1) and a monotonic arrival sequence is assigned in this single reader before any
        // fan-out (C2); each lane carries its own TerminatorState (the [ThreadStatic] invariant no longer
        // holds across parallel lanes).
        bool orderingEnabled = _binding.Ordering is not null;

        // One settlement budget per pass, shared by the sequential path and the ordered lanes. Declared before
        // the stage and disposed with the method scope, i.e. after orderedStage.CompleteAsync() has joined
        // every lane worker, so no lane can observe a disposed source.
        using var settlementBudget = new SettlementBudget(_timeProvider, cancellationToken);

        OrderedDispatchStage? orderedStage = orderingEnabled
            ? new OrderedDispatchStage(
                this, creditManager, ResolveLaneCount(), _binding.Ordering!, settlementBudget, cancellationToken)
            : null;

        // Monotonic arrival sequence — assigned in this single reader, in channel-read order, BEFORE any
        // fan-out. This is the only point with guaranteed ordering and is the FIFO anchor the local
        // partitioned layer (R8.6) builds per-key ordering on. A plain local long is correct because this
        // loop is the sole writer (single-reader invariant); no Interlocked needed.
        long arrivalSequence = 0;

        // Message-specific handoff faults seen back to back. Written only by this loop (single reader), so no
        // Interlocked. A redelivery of the message that faulted last is not a new fault (transports that
        // redeliver immediately would otherwise stop the endpoint with one poison message).
        int consecutiveHandoffFaults = 0;
        string? lastFaultedMessageId = null;

        // The primary fault of the read loop, kept so a failure while draining the lanes cannot replace it.
        Exception? loopFault = null;

        try
        {
            IAsyncEnumerable<InboundMessage> source = _adapter
                .ConsumeAsync(_binding.EndpointName, flowControl, cancellationToken);
            if (orderedStage is not null)
            {
                // Ordered path only: the sequential path keeps the raw adapter enumerable unchanged.
                source = StopAwareAsync(source, cancellationToken);
            }

            await foreach (InboundMessage message in source.ConfigureAwait(false))
            {
                long bodyLength = 0;
                bool creditGranted = false;
                long sequence;

                // The action used when the window below faults with a non-cancellation exception. It names
                // the phase that failed: a fault that is a property of the MESSAGE (header read, body length,
                // ordering-key resolution) is Nack so a poison delivery is not redelivered forever; a fault
                // that is a property of the RUNNER or its environment (credit wait, lane write) is Requeue.
                SettlementAction faultAction = SettlementAction.Nack;

                // Read -> handoff window: until the message reaches its owner (a lane after a successful
                // WriteAsync, or the sequential try/finally below) this read loop owns it. Cancellation or a
                // fault anywhere in this window must not leak the pooled buffer, the credit, or the delivery.
                // Nack behavior is transport-dependent: RabbitMQ and InMemory reject the delivery, while
                // ASB/SQS/Pub-Sub/Kafka redeliver it until the broker limit. A message-specific fault (Nack)
                // does not end the loop until MaxConsecutiveHandoffFaults distinct messages fault in a row;
                // an infrastructure fault (Requeue) and reaching that limit propagate the exception and end
                // the loop. PoisonContract is intentionally bypassed because the message never reached a lane.
                try
                {
                    // Message-specific phase (Nack): header and body-length reads.
                    // Capture the channel ID from the first message — all messages on the same
                    // ConsumeAsync stream share the same BW-ConsumerChannelId.
                    consumerChannelId ??= message.Headers.TryGetValue("BW-ConsumerChannelId", out string? channelId)
                        ? channelId
                        : null;

                    bodyLength = message.Body.Length;

                    // Runner-specific phase (Requeue): wait for credit (ADR-004: credit-based flow control).
                    faultAction = SettlementAction.Requeue;
                    while (creditManager.TryGrantCredits(1) == 0)
                    {
                        await creditManager.WaitForCreditAsync(cancellationToken).ConfigureAwait(false);
                    }

                    creditManager.TrackInflightBytes(bodyLength);
                    creditGranted = true;

                    // Assign the arrival sequence AFTER credit and BEFORE fan-out (ADR-026 §1c). Snapshot it
                    // into a local so the ordered path never closes over the mutating loop variable.
                    sequence = arrivalSequence++;

                    if (orderedStage is not null)
                    {
                        // Ordered path: fan out to a fixed lane. The lane owns its TerminatorState and runs its
                        // messages sequentially, so credit release / dispose / health-check happen on the lane
                        // when the message completes — not here. Until WriteAsync succeeds the read loop owns
                        // the message (a cancelled write does not enqueue it). (R8.5 lane assignment is interim;
                        // fixed-lane key hashing lands in R8.6.)

                        // Message-specific phase (Nack): ordering-key resolution depends on the headers.
                        faultAction = SettlementAction.Nack;
                        int laneIndex = orderedStage.ResolveLaneIndex(message, sequence);

                        // Runner-specific phase (Requeue): the lane write.
                        faultAction = SettlementAction.Requeue;
                        await orderedStage.WriteAsync(laneIndex, message, sequence, bodyLength).ConfigureAwait(false);
                        consecutiveHandoffFaults = 0;
                        lastFaultedMessageId = null;
                        continue;
                    }
                }
                catch (OperationCanceledException)
                {
                    await AbandonBeforeHandoffAsync(
                            message, creditManager, creditGranted, bodyLength, SettlementAction.Requeue)
                        .ConfigureAwait(false);
                    throw;
                }
                catch (Exception ex)
                {
                    string messageId = message.MessageId; // first statement: the message is disposed below

                    await AbandonBeforeHandoffAsync(message, creditManager, creditGranted, bodyLength, faultAction)
                        .ConfigureAwait(false);

                    if (faultAction == SettlementAction.Nack)
                    {
                        // A redelivery of the message that faulted last is not a new consecutive fault.
                        // An empty MessageId cannot be compared, so it always counts.
                        bool isRedelivery = !string.IsNullOrEmpty(messageId)
                            && string.Equals(messageId, lastFaultedMessageId, StringComparison.Ordinal);
                        if (!isRedelivery)
                        {
                            consecutiveHandoffFaults++;
                        }

                        lastFaultedMessageId = messageId;

                        if (consecutiveHandoffFaults < MaxConsecutiveHandoffFaults)
                        {
                            // Only the exception type is logged — its message may carry header (ordering-key) values.
                            LogHandoffFaultContinuing(
                                _binding.EndpointName,
                                messageId,
                                ex.GetType().Name,
                                consecutiveHandoffFaults,
                                MaxConsecutiveHandoffFaults);
                            _instrumentation.RecordFailure(
                                _binding.EndpointName, UnknownMessageType, HandoffFaultReason);
                            continue;
                        }
                    }

                    // Infrastructure fault, or the consecutive-fault limit was reached: the outer catch logs
                    // LogConsumeLoopFaulted and the loop ends.
                    throw;
                }

                // The message left the window: it is now owned by the sequential path below.
                consecutiveHandoffFaults = 0;
                lastFaultedMessageId = null;

                // Sequential path (per-key ordering OFF): unchanged pre-per-key-ordering behavior, using the
                // [ThreadStatic] terminator pool. Fully awaited before the next message is read.
                // ProcessMessageAsync now returns SettlementOutcome; settlement is performed here
                // (same semantics as before — byte-for-byte identical to pre-R8.12 behavior).
                TerminatorState terminatorState = _sequentialStageState ?? (t_terminatorState ??= new TerminatorState());
                try
                {
                    SettlementOutcome outcome = await ProcessMessageAsync(
                            message, terminatorState, sequence, bodyLength, cancellationToken)
                        .ConfigureAwait(false);

                    // Delayed redelivery endpoint only: a failed pipeline is settled by the stage, after the scope,
                    // span and any outbox transaction of the attempt are gone. An endpoint without the stage skips this.
                    if (_delayedRedeliveryStage is not null)
                    {
                        outcome = await ApplyStageAsync(message, terminatorState, outcome, isPoison: false, cancellationToken)
                            .ConfigureAwait(false);
                    }

                    // Sequential path: settle immediately (same as pre-R8.12).
                    // Log message-lost warning when NACKing with no DLX configured
                    // (same as pre-R8.12: the message will be permanently lost by the broker).
                    // On a delayed redelivery endpoint a Reject (the republish was unambiguously refused) loses the
                    // message as well, so it is reported the same way.
                    if ((outcome.Action == SettlementAction.Nack
                            || (outcome.Action == SettlementAction.Reject && _delayedRedeliveryStage is not null))
                        && !_binding.HasDeadLetterExchange)
                    {
                        LogMessageLostNoDlx(_binding.EndpointName, message.MessageId);
                    }

                    using SettlementBudget.Lease settlement = settlementBudget.Start();
                    try
                    {
                        // A settlement after the stop must still reach the broker, so Ack/Nack/Reject use the token of
                        // the settlement budget, never the already cancelled runner token. A requeue is never
                        // cancelled.
                        CancellationToken settleCt = outcome.Action == SettlementAction.Requeue
                            ? CancellationToken.None
                            : settlement.Token;
                        await _adapter.SettleAsync(outcome.Action, message, settleCt).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException ex) when (settlement.Token.IsCancellationRequested)
                    {
                        // The budget elapsed while the broker call was pending: the broker redelivers the message.
                        string discardedType = ex.GetType().Name;
                        LogSequentialSettlementDiscarded(
                            _binding.EndpointName, message.MessageId, outcome.Action, discardedType);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        // Only the exception type is logged — its message may carry broker or payload detail.
                        LogSequentialSettlementFailed(
                            _binding.EndpointName, message.MessageId, outcome.Action, ex.GetType().Name);
                    }

                    // A stop that was requested while this message was in progress ends the loop after its
                    // settlement (any action), instead of asking the adapter for the next delivery. For a
                    // cancellation-induced requeue this also avoids reading the same delivery over and over
                    // while shutting down. The catch (OperationCanceledException) filter below logs the exit;
                    // the finally block still runs to release credit, dispose the message, and check health.
                    cancellationToken.ThrowIfCancellationRequested();
                }
                finally
                {
                    creditManager.ReleaseInflight(1, bodyLength);

                    message.Dispose();

                    BusStatus healthStatus = _flowController.CheckHealth(_binding.EndpointName);
                    if (healthStatus == BusStatus.Degraded)
                    {
                        LogFlowControlDegraded(_binding.EndpointName);
                    }
                }
            }

            if (orderedStage is not null && cancellationToken.IsCancellationRequested)
            {
                // StopAwareAsync ended the loop without an exception; log the exit like the other stop paths.
                LogConsumeLoopCancelled(_binding.EndpointName);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            LogConsumeLoopCancelled(_binding.EndpointName);
        }
        catch (Exception ex)
        {
            loopFault = ex;
            LogConsumeLoopFaulted(_binding.EndpointName, ex);
            throw;
        }
        finally
        {
            ExceptionDispatchInfo? drainFault = null;

            // Drain in-flight lanes ALWAYS — on normal completion AND on cancellation/fault. CompleteAsync
            // completes the lane writers, so each lane's reader (which intentionally reads with
            // CancellationToken.None — see Lane.RunAsync) finishes draining its already-enqueued items
            // (settling + disposing them) and then exits; Task.WhenAll joins all lane workers. Skipping this
            // on cancellation would leak laneCount background tasks per endpoint and orphan in-flight
            // messages (never settled / disposed → pooled-buffer leak).
            try
            {
                if (orderedStage is not null)
                {
                    await orderedStage.CompleteAsync().ConfigureAwait(false);
                }
            }
            catch (Exception ex)
            {
                // Defensive: lane faults are handled inside the lane and do not escape, so this only sees
                // unexpected failures. It must neither skip the channel release below nor mask the primary
                // fault of the read loop; a stop-induced cancellation is not a fault.
                LogLaneDrainFaulted(_binding.EndpointName, ex.GetType().Name);
                if (loopFault is null
                    && !(ex is OperationCanceledException && cancellationToken.IsCancellationRequested))
                {
                    drainFault = ExceptionDispatchInfo.Capture(ex);
                }
            }
            finally
            {
                // Release the consumer channel so the broker can reclaim it.
                // CancellationToken.None is intentional — by the time we get here the original
                // cancellationToken is likely already cancelled (shutdown scenario), but the
                // close handshake with the broker must still complete cleanly. The time limit of that
                // handshake is applied by the transport regardless of this token, so a broker that never
                // answers cannot hold the endpoint shutdown.
                if (_channelManager is not null && consumerChannelId is not null)
                {
                    await _channelManager
                        .ReleaseConsumerChannelAsync(consumerChannelId, CancellationToken.None)
                        .ConfigureAwait(false);
                }
            }

            drainFault?.Throw();
        }
    }

    // Never asks the adapter for another message once a stop is requested: the check runs when the runner
    // requests the next item, before the inner MoveNextAsync. The runner does not call WithCancellation,
    // so the token is the one passed in (no extra linked token source is created).
    private static async IAsyncEnumerable<InboundMessage> StopAwareAsync(
        IAsyncEnumerable<InboundMessage> source,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await using IAsyncEnumerator<InboundMessage> inner = source.GetAsyncEnumerator(cancellationToken);
        while (!cancellationToken.IsCancellationRequested && await inner.MoveNextAsync().ConfigureAwait(false))
        {
            yield return inner.Current;
        }
    }

    /// <summary>
    /// Resolves the number of parallel dispatch lanes for the ordered path. Explicit
    /// <see cref="Abstractions.Configuration.IConsumerOrderingConfiguration.Concurrency"/> wins; otherwise
    /// falls back to the endpoint <see cref="EndpointBinding.ConcurrentMessageLimit"/> (C1 — the limit
    /// becomes load-bearing only on this path). Clamped to at least 1.
    /// </summary>
    private int ResolveLaneCount()
    {
        int configured = _binding.Ordering?.Concurrency ?? _binding.ConcurrentMessageLimit;
        return configured < 1 ? 1 : configured;
    }

    /// <summary>
    /// Returns a message that was read from the transport but never handed to its owner (the sequential
    /// try/finally or a lane) because the read-to-handoff window was abandoned — by cancellation or by a
    /// fault: settles it with <paramref name="action"/>, releases its credit if one was granted, and
    /// disposes it.
    /// </summary>
    /// <remarks>
    /// <see cref="SettlementAction.Requeue"/> puts the delivery back for another attempt.
    /// <see cref="SettlementAction.Nack"/> behavior is transport-dependent: RabbitMQ and InMemory reject the
    /// delivery, while ASB, SQS, Pub/Sub and Kafka redeliver it until the broker limit. The caller decides whether
    /// the consume loop continues (a message-specific fault, up to a limit of consecutive faults) or ends (an
    /// infrastructure fault); the endpoint is never restarted. <c>PoisonContract</c> is intentionally bypassed
    /// because the message never reached a lane.
    /// Cleanup never replaces the caller's in-flight exception: settlement errors are logged, and a credit
    /// release against an already disposed <see cref="CreditManager"/> is ignored, so the message is always
    /// disposed.
    /// </remarks>
    private async ValueTask AbandonBeforeHandoffAsync(
        InboundMessage message,
        CreditManager creditManager,
        bool creditGranted,
        long bodyLength,
        SettlementAction action)
    {
        try
        {
            if (action == SettlementAction.Nack && !_binding.HasDeadLetterExchange)
            {
                LogMessageLostNoDlx(_binding.EndpointName, message.MessageId);
            }

            // The runner token may already be cancelled; the settlement must still reach the transport.
            await _adapter.SettleAsync(action, message, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // Explicit handling: log and continue cleanup; the caller rethrows the original exception.
            LogSettlementError(_binding.EndpointName, message.MessageId, action, ex);
        }
        finally
        {
            try
            {
                if (creditGranted)
                {
                    creditManager.ReleaseInflight(1, bodyLength);
                }
            }
            catch (ObjectDisposedException)
            {
                // The credit manager is disposed only during endpoint teardown, when the accounting is moot.
                // Swallowed so it can neither skip message.Dispose() nor replace the caller's original fault.
            }
            finally
            {
                message.Dispose();

                BusStatus healthStatus = _flowController.CheckHealth(_binding.EndpointName);
                if (healthStatus == BusStatus.Degraded)
                {
                    LogFlowControlDegraded(_binding.EndpointName);
                }
            }
        }
    }

    /// <summary>
    /// Processes and settles a single message through the middleware pipeline using the supplied
    /// terminator state. Shared by the sequential path (per-key ordering OFF, <see cref="t_terminatorState"/>)
    /// and the ordered path (per-key ordering ON, per-lane terminator state). The caller owns credit release,
    /// message disposal, and the health-check; this method owns dispatch, metrics/activity, and settlement.
    /// </summary>
    /// <remarks>
    /// <paramref name="arrivalSequence"/> is the monotonic FIFO sequence assigned in the single reader before
    /// fan-out (ADR-026 §1c / C2). R8.5 propagates it to the dispatch stage; the local partitioned layer
    /// (R8.6) consumes it to order messages within a lane. It is not surfaced on the public
    /// <see cref="MessageContext"/> — it is an implementation detail of the local ordering layer.
    /// </remarks>
    /// <summary>
    /// Returns the settlement decision after dispatching. Settlement itself (calling
    /// <see cref="ITransportAdapter.SettleAsync"/>) is the CALLER's responsibility:
    /// <list type="bullet">
    /// <item>Sequential path (ordering OFF): the caller settles immediately after receiving the
    /// outcome — semantics byte-for-byte identical to pre-R8.12.</item>
    /// <item>Ordered path (ordering ON): <c>Lane.RunAsync</c> routes the outcome through
    /// <see cref="PoisonContract.HandleOutcomeAsync"/>, which owns settlement and the
    /// poison/anti-starvation contract.</item>
    /// </list>
    /// </summary>
    private async ValueTask<SettlementOutcome> ProcessMessageAsync(
        InboundMessage message,
        TerminatorState terminatorState,
        long arrivalSequence,
        long bodyLength,
        CancellationToken cancellationToken)
    {
        _ = arrivalSequence; // Consumed by the local partitioned ordering layer (R8.6); see remarks.

        SettlementAction action = SettlementAction.Nack;
        string messageType = "unknown";
        long startTimestamp = Stopwatch.GetTimestamp();
        Guid msgId = Guid.TryParse(message.MessageId, out Guid parsed) ? parsed : Guid.Empty;

        // The consume span is started BEFORE dispatch so it is Activity.Current inside the middleware and the
        // consumer: work the consumer does (publishes, sends, outgoing calls) becomes its child. The message type
        // is not known yet, so the span is named after the endpoint and renamed in the finally below.
        Activity? activity = null;

        try
        {
            activity = _instrumentation.StartConsumeActivity(
                _binding.EndpointName, _binding.EndpointName, msgId, message.Headers);

            terminatorState.Reset(this, cancellationToken);
            NextMiddleware terminator = terminatorState.Terminator;

            // Build MessageContext for the middleware pipeline.
            await using AsyncServiceScope scope = _scopeFactory.CreateAsyncScope();
            MessageContext context = new(
                messageId: msgId,
                headers: message.Headers,
                rawBody: message.Body,
                serviceProvider: scope.ServiceProvider,
                endpointName: _binding.EndpointName,
                cancellationToken: cancellationToken);

            // Resolve DI-registered middleware (e.g. TransactionalOutboxMiddleware).
            // DI middleware is scoped — must be resolved per-message from the current scope.
            // NOTE: TransactionalOutboxMiddleware wraps the entire processing including
            // retry, so DI middleware is placed BEFORE the static chain (Retry → DLQ).
            // This ensures the ambient TransactionScope from the outbox middleware is
            // active during both the initial attempt and any retry attempts.
            // Skip GetServices + ToArray when no DI middleware is registered (common case).
            IMessageMiddleware[] diMiddlewares = _hasDiMiddleware
                ? scope.ServiceProvider.GetServices<IMessageMiddleware>().ToArray()
                : [];

            // Build the full pipeline: DI middleware → static chain (Retry → DLQ) → terminator.
            // If no DI middleware is registered (typical case), invoke the static chain directly
            // to avoid per-message delegate allocations.
            // An endpoint without the delayed redelivery stage always runs the static chain; one with the stage
            // may run a shorter chain for a redelivered copy (single in-process attempt).
            MiddlewareChain chain = _delayedRedeliveryStage is null
                ? _staticChain
                : PrepareStageAttempt(message, context, terminatorState);

            if (_configuredMiddleware.Length > 0)
            {
                // Configured (AddMiddleware<T>) middleware runs outermost; the prebuilt pipeline of this terminator
                // state ends in a step that runs the DI middleware and the chain chosen above.
                await terminatorState.InvokeConfiguredAsync(context, chain, diMiddlewares).ConfigureAwait(false);
            }
            else if (diMiddlewares.Length == 0)
            {
                // Fast path: no configured and no DI middleware registered — no intermediate delegate.
                await chain.InvokeAsync(context, terminator).ConfigureAwait(false);
            }
            else
            {
                // Wrap DI middleware around the chain in FIFO order
                // (first registered = outermost = first to execute).
                NextMiddleware pipeline = WrapDiMiddleware(diMiddlewares, chain, terminator);
                await pipeline(context).ConfigureAwait(false);
            }

            // Check inbox filter BEFORE "no consumer matched" logic.
            // HasItems checks null without triggering lazy dictionary allocation.
            bool inboxFiltered = context.HasItems
                && context.Items.TryGetValue(
                    Abstractions.Pipeline.WellKnownItemKeys.InboxFiltered, out object? filtered)
                && filtered is true;

            if (!terminatorState.Dispatched && !inboxFiltered)
            {
                LogNoConsumerMatched(_binding.EndpointName, message.MessageId);

                // 17.10: record the silently-unhandled delivery as a metric instead of leaving it invisible.
                // Raw BW-RoutingKey is NEVER passed (ADR-030 §Security / routing-key-in-logs decision);
                // messageType for an unhandled delivery is intrinsically "unknown" (terminatorState.MessageType).
                _instrumentation.RecordFailure(
                    _binding.EndpointName, terminatorState.MessageType, UnhandledDeliveryReason);
            }

            action = (terminatorState.Dispatched || inboxFiltered)
                ? SettlementAction.Ack
                : SettlementAction.Reject;
            messageType = terminatorState.MessageType;

            // Record successful consume metrics.
            if (terminatorState.Dispatched)
            {
                double durationMs = Stopwatch.GetElapsedTime(startTimestamp).TotalMilliseconds;
                _instrumentation.RecordConsume(
                    _binding.EndpointName, messageType, durationMs, (int)bodyLength);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            action = SettlementAction.Requeue;
        }
        catch (Exception ex) when (cancellationToken.IsCancellationRequested && _isBusClosed())
        {
            // Not Nack: that would dead-letter the message, or lose it without a dead-letter exchange.
            LogConsumerInterruptedByStop(_binding.EndpointName, message.MessageId, ex.GetType().Name);
            action = SettlementAction.Requeue;
        }
        catch (Exception ex)
        {
            LogConsumerError(_binding.EndpointName, message.MessageId, ex);
            _instrumentation.RecordFailure(
                _binding.EndpointName, messageType, ex.GetType().Name);
            activity?.SetStatus(ActivityStatusCode.Error, ex.Message);
            action = SettlementAction.Nack;

            // Delayed redelivery endpoint: hand the failure to the caller, which settles it through the stage once
            // this method has returned (the scope, the span and the metric are closed by then).
            if (_delayedRedeliveryStage is not null)
            {
                terminatorState.StageFailure = ex;
                terminatorState.StageConsumeActivity = activity;
            }
        }
        finally
        {
            if (activity is not null)
            {
                // Same "{messageType} process" name the span had when it was started after dispatch; messageType
                // is still "unknown" when dispatch failed before the type was resolved. A failing ActivityListener
                // must never leave this method: the settlement continues and the consume loop keeps running.
                try
                {
                    activity.DisplayName = $"{messageType} process";
                    activity.Dispose();
                }
                catch (Exception ex)
                {
                    Guid? correlationId =
                        message.Headers.TryGetValue("correlation-id", out string? rawCorrelationId)
                        && Guid.TryParse(rawCorrelationId, out Guid parsedCorrelationId)
                            ? parsedCorrelationId
                            : null;
                    LogConsumeActivityStopFailed(_binding.EndpointName, msgId, correlationId, ex.GetType().Name);
                }
            }
        }

        return new SettlementOutcome(action, messageType);
    }

    /// <summary>
    /// Delayed redelivery endpoint only: marks the attempt in <see cref="MessageContext.Items"/> before the pipeline
    /// runs and returns the chain to run. A redelivered copy that must run a single in-process attempt gets the
    /// chain without the endpoint retry; every other delivery gets the static chain.
    /// </summary>
    private MiddlewareChain PrepareStageAttempt(
        InboundMessage message,
        MessageContext context,
        TerminatorState terminatorState)
    {
        DelayedRedeliveryStage stage = _delayedRedeliveryStage!;

        // Kept for the stage: it needs the context of the failed attempt for the dead-letter callback.
        terminatorState.StageContext = context;

        context.Items[WellKnownItemKeys.DelayedRedeliveryActive] = s_boxedTrue;
        if (RedeliveredDetection.IsRedelivered(message.Headers))
        {
            context.Items[WellKnownItemKeys.Redelivered] = s_boxedTrue;
        }

        if (!stage.UsesSingleAttempt(stage.ReadLevelCount(message.Headers)))
        {
            return _staticChain;
        }

        context.Items[InternalItemKeys.DelayedRedeliverySingleAttempt] = s_boxedTrue;
        return _singleAttemptChain!;
    }

    /// <summary>
    /// Delayed redelivery endpoint only: when the pipeline failed, lets the stage decide the settlement of the
    /// original message; otherwise returns <paramref name="outcome"/> unchanged. Always clears the failure and the
    /// context the attempt left in <paramref name="terminatorState"/>.
    /// </summary>
    private ValueTask<SettlementOutcome> ApplyStageAsync(
        InboundMessage message,
        TerminatorState terminatorState,
        SettlementOutcome outcome,
        bool isPoison,
        CancellationToken cancellationToken)
    {
        Exception? failure = terminatorState.StageFailure;
        MessageContext? context = terminatorState.StageContext;
        Activity? consumeActivity = terminatorState.StageConsumeActivity;
        terminatorState.StageFailure = null;
        terminatorState.StageContext = null;
        terminatorState.StageConsumeActivity = null;

        return failure is null
            ? new ValueTask<SettlementOutcome>(outcome)
            : SettleStageFailureAsync(message, context, failure, outcome, isPoison, consumeActivity, cancellationToken);
    }

    private async ValueTask<SettlementOutcome> SettleStageFailureAsync(
        InboundMessage message,
        MessageContext? context,
        Exception failure,
        SettlementOutcome outcome,
        bool isPoison,
        Activity? consumeActivity,
        CancellationToken cancellationToken)
    {
        // The stage is total: it always returns a settlement. The endpoint stop token reaches the transport
        // so a stop never hangs on a republish that waits for capacity.
        SettlementAction action = await _delayedRedeliveryStage!
            .SettleFailureAsync(
                message, context, failure, isPoison, outcome.MessageType, consumeActivity, cancellationToken)
            .ConfigureAwait(false);

        return outcome with { Action = action };
    }

    private async Task<(bool Dispatched, string MessageType)> DispatchMessageAsync(
        MessageContext context,
        CancellationToken cancellationToken)
    {
        bool dispatched;
        string messageType;
        string messageIdStr = context.MessageIdString;

        // First stage — typed-consumer selection. The guard (ADR-FIX-2) routes endpoints that declare
        // no routing-key patterns and no AcceptUntyped() to the bit-identical pre-ADR-030 legacy path;
        // endpoints with the feature active take the pattern-aware path (ADR-030 D4 layers 1-2).
        if (!_hasAnyRoutingKeys)
        {
            (dispatched, messageType) = await SelectTypedLegacyAsync(context, messageIdStr, cancellationToken)
                .ConfigureAwait(false);
        }
        else
        {
            (dispatched, messageType) = await SelectTypedWithPatternsAsync(context, messageIdStr, cancellationToken)
                .ConfigureAwait(false);
        }

        // If no typed consumer matched, try saga dispatchers.
        // Each dispatcher tries to deserialize the body as one of its registered event types.
        if (!dispatched && _sagaDispatchers.Length > 0)
        {
            foreach (ISagaMessageDispatcher sagaDispatcher in _sagaDispatchers)
            {
                try
                {
                    bool sagaHandled = await sagaDispatcher.TryDispatchAsync(
                        context.RawBody,
                        context.Headers,
                        messageIdStr,
                        _binding.EndpointName,
                        _publishEndpoint,
                        _sendEndpointProvider,
                        _deserializerResolver,
                        cancellationToken).ConfigureAwait(false);

                    if (sagaHandled)
                    {
                        messageType = sagaDispatcher.StateMachineType.Name;
                        dispatched = true;
                        break;
                    }
                }
                catch (Abstractions.Exceptions.BareWireSerializationException ex)
                {
                    LogDeserializationFailed(_binding.EndpointName, messageIdStr, ex);
                }
            }
        }

        // If no typed consumer or saga matched, fall through to raw consumers.
        // Raw consumers accept any payload — all registered raw consumers are invoked.
        if (!dispatched && _rawInvokers.Length > 0)
        {
            foreach (ConsumerInvokerFactory.RawInvokerDelegate rawInvoker in _rawInvokers)
            {
                await rawInvoker(
                    _scopeFactory,
                    context.RawBody,
                    context.Headers,
                    messageIdStr,
                    _publishEndpoint,
                    _sendEndpointProvider,
                    _deserializerResolver,
                    cancellationToken).ConfigureAwait(false);
            }

            messageType = "raw";
            dispatched = true;
        }

        return (dispatched, messageType);
    }

    /// <summary>
    /// Selects the <see cref="IDeserializerResolver"/> for consumer at index <paramref name="i"/>,
    /// implementing D4 per-consumer precedence (task 18.5).
    /// </summary>
    /// <param name="i">Zero-based index into <see cref="_invokers"/> / <see cref="_binding"/> consumers.</param>
    /// <returns>
    /// <list type="bullet">
    ///   <item><description>
    ///     <b>No opt-in path</b> (<see cref="_hasAnyMtEnvelope"/> is <see langword="false"/>):
    ///     returns the shared <see cref="_deserializerResolver"/> reference — zero allocation, bit-identical
    ///     to the pre-18.5 behavior (gate for the 0-B/op benchmark, task 18.8).
    ///   </description></item>
    ///   <item><description>
    ///     <b>Consumer is MT-marked</b> (<see cref="_consumerUseMtEnvelope"/>[i] is <see langword="true"/>):
    ///     returns <see cref="_mtResolver"/> — a <see cref="SingleDeserializerResolver"/> wrapping the
    ///     MT envelope deserializer resolved from the global chain. Content-type is ignored; the MT
    ///     deserializer always wins (per-consumer &gt; per-endpoint &gt; global).
    ///   </description></item>
    ///   <item><description>
    ///     <b>Consumer is not MT-marked</b>: returns <see cref="_deserializerResolver"/> (per-endpoint
    ///     or global resolver as supplied by <c>BareWireBusControl.StartAsync</c>).
    ///   </description></item>
    /// </list>
    /// <para>
    /// <b>Format-mismatch</b>: when the MT resolver is returned for a raw (non-envelope) delivery,
    /// the MT deserializer returns <see langword="null"/> → <see cref="Abstractions.Exceptions.UnknownPayloadException"/>.
    /// Settlement is path-dependent: <b>Nack</b> on typed-header / pattern layers 1-2 (no local catch,
    /// propagates to the outer catch in <see cref="ProcessMessageAsync"/>); <b>Reject</b> on the
    /// legacy fallback loop and untyped layer 3 (local catch → falls through to layer 4).
    /// </para>
    /// </returns>
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
    private IDeserializerResolver ResolverFor(int i) =>
        _hasAnyMtEnvelope && _consumerUseMtEnvelope[i] ? _mtResolver! : _deserializerResolver;

    /// <summary>
    /// Invokes the selected typed consumer. Non-async fast path: when the consumer has no retry policy of its
    /// own this is a direct pass-through to the invoker (no async state machine, no extra allocation).
    /// </summary>
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
    private Task InvokeSelectedConsumer(
        int index,
        MessageContext context,
        string messageIdStr,
        CancellationToken cancellationToken) =>
        _hasAnyConsumerRetry && _consumerRetry[index] is not null && !RunsSingleAttempt(context)
            ? InvokeWithConsumerRetryAsync(index, context, cancellationToken)
            : _invokers[index](
                _scopeFactory,
                context.RawBody,
                context.Headers,
                messageIdStr,
                _publishEndpoint,
                _sendEndpointProvider,
                ResolverFor(index),  // D4: per-consumer MT envelope override (task 18.5)
                _binding.EndpointName,
                cancellationToken);

    /// <summary>
    /// Whether this delivery runs a single in-process attempt (a redelivered copy on a delayed redelivery endpoint),
    /// so the consumer's own retry policy is skipped. Checked only on endpoints with the stage, and without
    /// allocating the Items dictionary.
    /// </summary>
    private bool RunsSingleAttempt(MessageContext context) =>
        _delayedRedeliveryStage is not null
        && context.HasItems
        && context.Items.ContainsKey(InternalItemKeys.DelayedRedeliverySingleAttempt);

    /// <summary>
    /// Runs the consumer's own retry policy around the selected invoker. When the policy is exhausted the
    /// failure is flagged so the endpoint-level <see cref="RetryMiddleware"/> does not re-run the consumer.
    /// </summary>
    private async Task InvokeWithConsumerRetryAsync(
        int index,
        MessageContext context,
        CancellationToken cancellationToken)
    {
        _ = cancellationToken; // The terminator reads the same token from the context.

        try
        {
            await _consumerRetry[index]!.InvokeAsync(context, _consumerRetryTerminators[index]!)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Consumer policy exhausted (or the exception is not covered by it): the endpoint retry must not
            // re-run this consumer.
            context.Items[InternalItemKeys.ConsumerRetryExhausted] = true;
            throw;
        }

        // OUTSIDE the marker-setting catch: a captured deserialization failure is rethrown WITHOUT the marker,
        // so the "try next invoker" fallback keeps the endpoint retry semantics for the next consumer.
        if (context.HasItems
            && context.Items.Remove(InternalItemKeys.ConsumerRetryCapturedException, out object? captured))
        {
            ((System.Runtime.ExceptionServices.ExceptionDispatchInfo)captured!).Throw();
        }
    }

    /// <summary>
    /// Single attempt of a consumer under its own retry policy. Deserialization failures are deterministic,
    /// so they are captured (failure path only) instead of being retried, and rethrown by the caller.
    /// </summary>
    private async Task InvokeConsumerAttemptAsync(int index, MessageContext context)
    {
        try
        {
            await _invokers[index](
                _scopeFactory,
                context.RawBody,
                context.Headers,
                context.MessageIdString,
                _publishEndpoint,
                _sendEndpointProvider,
                ResolverFor(index),
                _binding.EndpointName,
                context.CancellationToken).ConfigureAwait(false);
        }
        catch (Abstractions.Exceptions.UnknownPayloadException ex)
        {
            context.Items[InternalItemKeys.ConsumerRetryCapturedException] =
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(ex);
        }
        catch (Abstractions.Exceptions.BareWireSerializationException ex)
        {
            context.Items[InternalItemKeys.ConsumerRetryCapturedException] =
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(ex);
        }
    }

    /// <summary>
    /// Bit-identical pre-ADR-030 typed selection: the BW-MessageType fast path (break-on-first by
    /// type name) plus the legacy blind sequential-deserialize fallback for type-less deliveries.
    /// Reached only when <see cref="_hasAnyRoutingKeys"/> is <see langword="false"/> (ADR-FIX-2 —
    /// endpoints with no routing keys and no <c>AcceptUntyped()</c> behave exactly as before).
    /// </summary>
    private async Task<(bool Dispatched, string MessageType)> SelectTypedLegacyAsync(
        MessageContext context,
        string messageIdStr,
        CancellationToken cancellationToken)
    {
        bool dispatched = false;
        string messageType = "unknown";

        // --- Header-based routing (fast path) ---
        // When BW-MessageType header is present, route directly to the matching consumer
        // by type name. This avoids ambiguous deserialization of structurally similar
        // record types (e.g. PaymentEvent deserialized as OrderEvent by System.Text.Json).
        // Pattern: mirrors SagaMessageDispatcher.TryDispatchAsync() header-first routing.
        if (context.Headers.TryGetValue("BW-MessageType", out string? bwMessageType)
            && !string.IsNullOrEmpty(bwMessageType))
        {
            for (int i = 0; i < _invokers.Length; i++)
            {
                if (string.Equals(_consumerMessageTypeNames[i], bwMessageType, StringComparison.Ordinal))
                {
                    await InvokeSelectedConsumer(i, context, messageIdStr, cancellationToken).ConfigureAwait(false);
                    messageType = _consumerMessageTypeNames[i];
                    dispatched = true;
                    break;
                }
            }
        }
        else
        {
            // --- Fallback: deserialization-based routing (legacy / raw interop) ---
            // When no BW-MessageType header is present, try each invoker sequentially;
            // first successful deserialization wins. Preserves backward compatibility
            // with external systems and raw interop scenarios.
            for (int i = 0; i < _invokers.Length; i++)
            {
                try
                {
                    await InvokeSelectedConsumer(i, context, messageIdStr, cancellationToken).ConfigureAwait(false);
                    messageType = _binding.Consumers[i].MessageType.Name;
                    dispatched = true;
                    break;
                }
                catch (Abstractions.Exceptions.UnknownPayloadException)
                {
                    // This invoker's message type doesn't match — try the next one.
                    continue;
                }
                catch (Abstractions.Exceptions.BareWireSerializationException ex)
                {
                    // Deserialization failed for this invoker — log and try the next one.
                    LogDeserializationFailed(_binding.EndpointName, messageIdStr, ex);
                    continue;
                }
            }
        }

        return (dispatched, messageType);
    }

    /// <summary>
    /// Pattern-aware typed selection (ADR-030 D4 layers 1-2). Reached only when
    /// <see cref="_hasAnyRoutingKeys"/> is <see langword="true"/>.
    /// <list type="bullet">
    ///   <item><description>
    ///     <b>Layer 1</b> — among consumers of the resolved type whose pattern set matches the
    ///     delivery's <c>BW-RoutingKey</c>, the most specific matched pattern wins (D5 metric;
    ///     first-registered on an unresolvable tie, plus a warning).
    ///   </description></item>
    ///   <item><description>
    ///     <b>Layer 2</b> — no pattern matched → the type's first-registered catch-all consumer
    ///     (empty pattern set) takes over; a warning fires when the delivery carried a routing key,
    ///     nothing matched, and no catch-all exists.
    ///   </description></item>
    /// </list>
    /// When <c>BW-MessageType</c> is absent (type-less delivery), this delegates to
    /// <see cref="SelectUntypedAsync"/> (layer 3, 17.9) — the delivery is routed by routing-key
    /// pattern to a consumer that has opted in via <c>AcceptUntyped()</c>; if no candidate exists it
    /// falls through to the shared saga/raw handling. The raw routing key is never written to logs
    /// (ADR-030 §Security — it is producer-controlled, untrusted input).
    /// </summary>
    private async Task<(bool Dispatched, string MessageType)> SelectTypedWithPatternsAsync(
        MessageContext context,
        string messageIdStr,
        CancellationToken cancellationToken)
    {
        if (!context.Headers.TryGetValue("BW-MessageType", out string? bwMessageType)
            || string.IsNullOrEmpty(bwMessageType))
        {
            // Type-less delivery — delegate to layer 3 (type-less raw-first dispatch, ADR-030 D4 §3, 17.9).
            return await SelectUntypedAsync(context, messageIdStr, cancellationToken).ConfigureAwait(false);
        }

        // D-V1: read BW-RoutingKey via TryGetValue — the IReadOnlyDictionary indexer throws
        // KeyNotFoundException when the header is absent (e.g. non-RabbitMQ transports). The value is
        // already a string, so AsSpan() over it allocates nothing on the hot path.
        context.Headers.TryGetValue("BW-RoutingKey", out string? routingKeyValue);
        ReadOnlySpan<char> routingKey = (routingKeyValue ?? string.Empty).AsSpan();

        // ── Layer 1: most specific matched pattern across consumers of this type (zero-alloc scan) ──
        // A pairwise scan reusing CompareSpecificity is the only zero-alloc option — building a
        // ReadOnlySpan<CompiledTopicPattern> of candidates for SelectMostSpecific would require a
        // managed-type stackalloc (CS0208) or a per-delivery list allocation (violates the 0-B/op gate).
        int bestIdx = -1;
        CompiledTopicPattern bestPattern = default;
        bool unresolvedTie = false;

        for (int i = 0; i < _invokers.Length; i++)
        {
            if (!string.Equals(_consumerMessageTypeNames[i], bwMessageType, StringComparison.Ordinal))
            {
                continue;
            }

            CompiledTopicPattern[] patterns = _consumerPatterns[i];
            if (patterns.Length == 0)
            {
                continue; // catch-all does not participate in layer 1
            }

            // Most specific of THIS consumer's own patterns that actually match the routing key.
            int localMatch = -1;
            CompiledTopicPattern localBest = default;
            for (int p = 0; p < patterns.Length; p++)
            {
                if (!s_topicMatcher.IsMatch(in patterns[p], routingKey))
                {
                    continue;
                }

                if (localMatch == -1 || s_topicMatcher.CompareSpecificity(in patterns[p], in localBest) > 0)
                {
                    localMatch = p;
                    localBest = patterns[p];
                }
            }

            if (localMatch == -1)
            {
                continue; // this consumer has no matching pattern
            }

            // Cross-consumer comparison: most-specific-wins, first-registered on tie.
            if (bestIdx == -1)
            {
                bestIdx = i;
                bestPattern = localBest;
                unresolvedTie = false;
            }
            else
            {
                int cmp = s_topicMatcher.CompareSpecificity(in localBest, in bestPattern);
                if (cmp > 0)
                {
                    bestIdx = i;
                    bestPattern = localBest;
                    unresolvedTie = false;
                }
                else if (cmp == 0)
                {
                    unresolvedTie = true; // first-registered wins (bestIdx unchanged)
                }
            }
        }

        if (bestIdx != -1)
        {
            if (unresolvedTie)
            {
                LogAmbiguousRoutingKeyMatch(_binding.EndpointName, messageIdStr);
            }

            await InvokeSelectedConsumer(bestIdx, context, messageIdStr, cancellationToken).ConfigureAwait(false);
            return (true, _consumerMessageTypeNames[bestIdx]);
        }

        // ── Layer 2: no pattern matched → first-registered catch-all of this type ──
        for (int i = 0; i < _invokers.Length; i++)
        {
            if (string.Equals(_consumerMessageTypeNames[i], bwMessageType, StringComparison.Ordinal)
                && _consumerPatterns[i].Length == 0)
            {
                await InvokeSelectedConsumer(i, context, messageIdStr, cancellationToken).ConfigureAwait(false);
                return (true, _consumerMessageTypeNames[i]);
            }
        }

        // No matched pattern and no catch-all. Warn only when a routing key was present (the producer
        // intended routing but nothing handled it). The raw key is NOT logged (ADR-030 §Security).
        if (!routingKey.IsEmpty)
        {
            LogNoRoutingKeyMatch(_binding.EndpointName, messageIdStr);
        }

        return (false, "unknown");
    }

    // Consecutive message-specific handoff faults (on distinct messages) tolerated before the consume loop
    // is stopped. Guards against an infrastructure fault misclassified as a message fault spinning the loop.
    internal const int MaxConsecutiveHandoffFaults = 10;

    // error_type tag for a message Nacked before handoff (reuses RecordFailure; stable metric-tag contract).
    private const string HandoffFaultReason = "HandoffFault";

    // messageType tag used when the message type is not known (the message never reached a consumer).
    private const string UnknownMessageType = "unknown";

    /// <summary>
    /// Maximum accepted raw-body size (in bytes) for the type-less dispatch path (layer 3) before
    /// deserialization is attempted. Secure-by-default v1 internal constant — the payload is
    /// producer-controlled and untrusted on this path; enforcing a cap prevents large-payload DoS.
    /// Per-endpoint configurability is deferred to 17.11 (trust-boundary type-less gate).
    /// </summary>
    private const long MaxUntypedPayloadBytes = 1L * 1024 * 1024; // 1 MiB

    // 17.10 (ADR-030 D4 layer 4): error_type tag category for the silently-unhandled-delivery metric.
    // Reuses the existing failed-message counter via IBareWireInstrumentation.RecordFailure — no new
    // public API / approved.txt change. Stable metric-tag contract (locked by tests).
    private const string UnhandledDeliveryReason = "UnhandledDelivery";

    /// <summary>
    /// Layer 3 type-less raw-first dispatch (ADR-030 D4 §3, 17.9). Reached only when
    /// <c>BW-MessageType</c> is absent AND <see cref="_hasAnyRoutingKeys"/> is
    /// <see langword="true"/> (guard ADR-FIX-2 routes here via
    /// <see cref="SelectTypedWithPatternsAsync"/>).
    /// <list type="bullet">
    ///   <item><description>
    ///     <b>Candidacy (ADR-FIX-1, secure-by-default):</b> a consumer is a candidate only when
    ///     <c>AcceptUntyped()</c> was declared (<c>_consumerAcceptUntyped[i] == true</c>) AND the
    ///     consumer has at least one routing-key pattern (<c>_consumerPatterns[i].Length &gt; 0</c>).
    ///     Catch-all consumers (empty pattern set) and consumers without <c>AcceptUntyped()</c> are
    ///     never candidates — this is the primary security gate.
    ///   </description></item>
    ///   <item><description>
    ///     <b>Selection:</b> most-specific-wins via the same zero-alloc pairwise
    ///     <see cref="TopicPatternMatcher.CompareSpecificity"/> scan as layer 1; first-registered on
    ///     an unresolvable tie (plus a warning). No LINQ, no closures, no per-delivery allocation.
    ///   </description></item>
    ///   <item><description>
    ///     <b>Type-less hardening:</b> payload size is checked against
    ///     <see cref="MaxUntypedPayloadBytes"/> BEFORE deserialization; oversized payloads fall
    ///     through without deserialization. The raw-first deserializer path
    ///     (<c>SystemTextJsonRawDeserializer</c>) uses <c>BareWireJsonSerializerOptions.Default</c>
    ///     which carries no polymorphic <c>TypeInfoResolver</c> and the default STJ
    ///     <c>MaxDepth</c> (64). These are guarantees on the JSON raw-deserializer path only; a
    ///     non-JSON content-type resolves through <c>_deserializerResolver</c> per its own rules.
    ///     Semantic shape validation (SEC-13 <c>SchemaValidationMiddleware</c>) is deferred to 17.11
    ///     (GAP-1/GAP-3); residual type-confusion risk is documented in ADR-030 (l. 136).
    ///   </description></item>
    ///   <item><description>
    ///     <b>Deserialization errors (ADR-001 raw-first):</b>
    ///     <see cref="Abstractions.Exceptions.UnknownPayloadException"/> (null payload) or
    ///     <see cref="Abstractions.Exceptions.BareWireSerializationException"/> (malformed JSON /
    ///     exceeded <c>MaxDepth</c>) → <c>(false, "unknown")</c> → falls through to layer 4
    ///     (saga/raw → undispatched + Reject). Exception message is NOT logged (SEC-2 / decision #4
    ///     — <c>JsonException.Message</c> can embed foreign JSON fragments); only the type name is
    ///     recorded.
    ///   </description></item>
    /// </list>
    /// </summary>
    private async Task<(bool Dispatched, string MessageType)> SelectUntypedAsync(
        MessageContext context,
        string messageIdStr,
        CancellationToken cancellationToken)
    {
        // PERF-1: O(1) early-out — avoids full scan when no consumer has opted in.
        if (!_hasAnyAcceptUntyped)
        {
            return (false, "unknown");
        }

        // BW-RoutingKey: producer-controlled, untrusted input — NEVER logged as a raw value
        // (ADR-030 §Security). AsSpan() over the existing string is zero-alloc.
        context.Headers.TryGetValue("BW-RoutingKey", out string? routingKeyValue);
        ReadOnlySpan<char> routingKey = (routingKeyValue ?? string.Empty).AsSpan();

        // ── Most-specific-wins pairwise scan (zero-alloc, mirrors layer 1) ──
        // A pairwise scan reusing CompareSpecificity is the only zero-alloc option — building a
        // ReadOnlySpan<CompiledTopicPattern> of candidates would require managed-type stackalloc
        // (CS0208) or a per-delivery list allocation (violates the 0-B/op gate). Same rationale as
        // the layer 1 comment above.
        int bestIdx = -1;
        CompiledTopicPattern bestPattern = default;
        bool unresolvedTie = false;

        for (int i = 0; i < _invokers.Length; i++)
        {
            // ADR-FIX-1 — secure-by-default candidacy: both conditions required.
            if (!_consumerAcceptUntyped[i])
            {
                continue; // consumer did not opt in to type-less delivery
            }

            CompiledTopicPattern[] patterns = _consumerPatterns[i];
            if (patterns.Length == 0)
            {
                continue; // D8: catch-all (empty pattern set) does not participate in layer 3
            }

            // Most specific of THIS consumer's own patterns that actually match the routing key.
            int localMatch = -1;
            CompiledTopicPattern localBest = default;
            for (int p = 0; p < patterns.Length; p++)
            {
                if (!s_topicMatcher.IsMatch(in patterns[p], routingKey))
                {
                    continue;
                }

                if (localMatch == -1 || s_topicMatcher.CompareSpecificity(in patterns[p], in localBest) > 0)
                {
                    localMatch = p;
                    localBest = patterns[p];
                }
            }

            if (localMatch == -1)
            {
                continue; // no pattern on this consumer matched the routing key
            }

            // Cross-consumer comparison: most-specific-wins, first-registered on tie.
            if (bestIdx == -1)
            {
                bestIdx = i;
                bestPattern = localBest;
                unresolvedTie = false;
            }
            else
            {
                int cmp = s_topicMatcher.CompareSpecificity(in localBest, in bestPattern);
                if (cmp > 0)
                {
                    bestIdx = i;
                    bestPattern = localBest;
                    unresolvedTie = false;
                }
                else if (cmp == 0)
                {
                    unresolvedTie = true; // first-registered wins (bestIdx unchanged)
                }
            }
        }

        if (bestIdx == -1)
        {
            return (false, "unknown"); // no candidate — falls through to layer 4 (saga/raw → Reject)
        }

        if (unresolvedTie)
        {
            // Raw routing-key NOT passed to the logger (ADR-030 §Security).
            LogAmbiguousRoutingKeyMatch(_binding.EndpointName, messageIdStr);
        }

        // ── Type-less hardening: enforce payload size limit BEFORE deserialization ──
        // ReadOnlySequence<byte>.Length is O(1) and alloc-free (derived from SequencePosition
        // indices). The check is on this path only — typed deliveries carry BW-MessageType set by
        // a BareWire producer (trusted), so a per-message cap is not applied there.
        if (context.RawBody.Length > MaxUntypedPayloadBytes)
        {
            // Raw routing-key and payload contents NOT logged (ADR-030 §Security).
            LogUntypedPayloadTooLarge(_binding.EndpointName, messageIdStr);
            return (false, "unknown"); // oversized → no deserialization → layer 4 (Reject)
        }

        // ADR-001 raw-first: deserialize the untrusted foreign payload to the candidate consumer's
        // declared TMessage. BareWireJsonSerializerOptions.Default (used by SystemTextJsonRawDeserializer)
        // has no TypeInfoResolver (no polymorphic dispatch) and the default STJ MaxDepth (64).
        try
        {
            await InvokeSelectedConsumer(bestIdx, context, messageIdStr, cancellationToken).ConfigureAwait(false);

            return (true, _consumerMessageTypeNames[bestIdx]);
        }
        catch (Abstractions.Exceptions.UnknownPayloadException)
        {
            // Deserializer returned null (empty/unrecognisable payload) → not dispatched → layer 4.
            return (false, "unknown");
        }
        catch (Abstractions.Exceptions.BareWireSerializationException ex)
        {
            // SEC-2 / decision #4: log ONLY the exception type name — NOT the full exception or its
            // message, because JsonException.Message can embed foreign JSON path/token fragments.
            LogUntypedDeserializationFailed(_binding.EndpointName, messageIdStr, ex.GetType().Name);
            return (false, "unknown");
        }
    }

    // Runs the scoped DI middleware around the chain, then the chain and the terminator.
    private static Task RunInnerAsync(
        MessageContext context,
        IMessageMiddleware[] diMiddlewares,
        MiddlewareChain chain,
        NextMiddleware terminator)
    {
        return diMiddlewares.Length == 0
            ? chain.InvokeAsync(context, terminator)
            : WrapDiMiddleware(diMiddlewares, chain, terminator)(context);
    }

    private static NextMiddleware WrapDiMiddleware(
        IMessageMiddleware[] diMiddlewares,
        MiddlewareChain staticChain,
        NextMiddleware terminator)
    {
        NextMiddleware pipeline = ctx => staticChain.InvokeAsync(ctx, terminator);
        for (int i = diMiddlewares.Length - 1; i >= 0; i--)
        {
            IMessageMiddleware mw = diMiddlewares[i];
            NextMiddleware next = pipeline;
            pipeline = ctx => mw.InvokeAsync(ctx, next);
        }

        return pipeline;
    }

    // Thread-local pooling avoids ~40 B per-message allocation.
    // Safe on the SEQUENTIAL path (per-key ordering OFF) because that path is a single-reader consume loop
    // fully awaited before the next message. The ORDERED path (ADR-026) does NOT use this [ThreadStatic] —
    // parallel lanes would interleave it — and instead gives each lane its own TerminatorState
    // (see OrderedDispatchStage). The default-OFF invariant keeps this field byte-for-byte unchanged.
    // A runner WITH the delayed redelivery stage does not use it either (see _sequentialStageState): the stage's
    // per-message fields would be clobbered by other runners resuming on the same thread.
    [ThreadStatic]
    private static TerminatorState? t_terminatorState;

    /// <summary>
    /// The settlement decision returned by <see cref="ProcessMessageAsync"/>. A
    /// <see langword="readonly record struct"/> (no allocation per-message — ADR-003, PERF-2).
    /// Settlement (calling <see cref="ITransportAdapter.SettleAsync"/>) is the caller's
    /// responsibility; this type is the transport of the decision only.
    /// </summary>
    private readonly record struct SettlementOutcome(SettlementAction Action, string MessageType);

    private sealed class TerminatorState
    {
        private ReceiveEndpointRunner _runner = null!;
        private CancellationToken _ct;

        public bool Dispatched;
        public string MessageType = "unknown";

        // Delayed redelivery endpoint only: the failure that left the pipeline and the context of that attempt,
        // handed from ProcessMessageAsync to its caller, which settles through the stage. Cleared by the caller.
        public Exception? StageFailure;
        public MessageContext? StageContext;

        // The already stopped consume span of the failed attempt, read-only input of the stage span (parent + link).
        // Set together with StageFailure, cleared by ApplyStageAsync; Reset deliberately leaves it alone.
        public Activity? StageConsumeActivity;

        // Per-message inputs of the innermost step of the configured-middleware pipeline; cleared as soon as it runs.
        private MiddlewareChain? _innerChain;
        private IMessageMiddleware[]? _innerDiMiddlewares;

        // Built once for the runner this state is bound to (null when the runner has no configured middleware).
        private NextMiddleware? _configuredPipeline;
        private ReceiveEndpointRunner? _pipelineRunner;

        // One cached delegate for the lifetime of this state: no per-message method-group allocation.
        private readonly NextMiddleware _terminator;

        public TerminatorState()
        {
            _terminator = InvokeAsync;
        }

        public NextMiddleware Terminator => _terminator;

        internal void Reset(ReceiveEndpointRunner runner, CancellationToken ct)
        {
            if (!ReferenceEquals(_pipelineRunner, runner))
            {
                _pipelineRunner = runner;
                _configuredPipeline = runner._configuredMiddleware.Length > 0 ? BuildConfiguredPipeline(runner) : null;
            }

            _runner = runner;
            _ct = ct;
            Dispatched = false;
            MessageType = "unknown";
        }

        private NextMiddleware BuildConfiguredPipeline(ReceiveEndpointRunner runner)
        {
            // Innermost step: scoped DI middleware -> chain -> terminator, using this message's inputs.
            NextMiddleware next = InvokeInnerAsync;
            IMessageMiddleware[] configured = runner._configuredMiddleware;
            for (int i = configured.Length - 1; i >= 0; i--)
            {
                IMessageMiddleware middleware = configured[i];
                NextMiddleware capturedNext = next;
                next = ctx => middleware.InvokeAsync(ctx, capturedNext);
            }

            return next;
        }

        internal Task InvokeConfiguredAsync(
            MessageContext context,
            MiddlewareChain chain,
            IMessageMiddleware[] diMiddlewares)
        {
            _innerChain = chain;
            _innerDiMiddlewares = diMiddlewares;
            return _configuredPipeline!(context);
        }

        private Task InvokeInnerAsync(MessageContext ctx)
        {
            MiddlewareChain chain = _innerChain!;
            IMessageMiddleware[] diMiddlewares = _innerDiMiddlewares!;
            _innerChain = null;
            _innerDiMiddlewares = null;
            return RunInnerAsync(ctx, diMiddlewares, chain, _terminator);
        }

        public async Task InvokeAsync(MessageContext ctx)
        {
            (Dispatched, MessageType) = await _runner.DispatchMessageAsync(ctx, _ct)
                .ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Bounded keyed-concurrency dispatch stage for the per-key ordering ON path (ADR-026 §1 — local layer).
    /// Holds a fixed set of <c>laneCount</c> lanes (C1: <c>laneCount</c> derives from
    /// <see cref="ResolveLaneCount"/>); the single reader fans a message out to one lane (this stage), and
    /// each lane processes its messages strictly sequentially with its OWN terminator state (so the
    /// <see cref="t_terminatorState"/> single-reader invariant is not violated across parallel lanes). The
    /// lane owns credit release, message disposal, and the health-check for the messages it runs.
    /// </summary>
    /// <remarks>
    /// The message→lane assignment is fixed-lane key hashing (R8.6): the ordering key is resolved in the
    /// single reader and hashed to one of the fixed lanes via <see cref="OrderingKeyResolver"/>, so the SAME
    /// key always lands on the SAME lane (the per-key ordering guarantee — ADR-026 §6, P3). Different keys may
    /// share a lane (partitioned model); keyless messages fall back to round-robin over the arrival sequence.
    /// Lane queues are bounded (axis 2 — ADR-026 §7, P2): each lane's channel has a depth of
    /// <c>ceil(PrefetchCount / laneCount)</c>, minimum 1. Lane workers drain independently of the
    /// single reader, so a full lane or exhausted credit (axis 1) causes a transient stall of the
    /// reader — not a deadlock, not permanent isolation loss. This is the accepted trade-off for
    /// ordering-ON (opt-in, default-OFF). The bound is on message count only, NOT bytes
    /// (<c>MaxInFlightBytes</c> does not gate intake — ADR-026 §7). Poison/anti-starvation per
    /// partition is R8.12.
    /// </remarks>
    private sealed class OrderedDispatchStage
    {
        private readonly ReceiveEndpointRunner _runner;
        private readonly CreditManager _creditManager;
        private readonly CancellationToken _cancellationToken;
        private readonly Lane[] _lanes;
        private readonly IConsumerOrderingConfiguration _ordering;
        private readonly MappingEpochTracker _epochTracker;

        // A lane settles after the runner was told to stop, so the settlement must not use the runner's
        // (already cancelled) token. Owned by RunAsync.
        private readonly SettlementBudget _settlementBudget;

        internal OrderedDispatchStage(
            ReceiveEndpointRunner runner,
            CreditManager creditManager,
            int laneCount,
            IConsumerOrderingConfiguration ordering,
            SettlementBudget settlementBudget,
            CancellationToken cancellationToken)
        {
            _runner = runner;
            _creditManager = creditManager;
            _cancellationToken = cancellationToken;
            _ordering = ordering;
            _settlementBudget = settlementBudget;

            int laneDepth = OrderedDispatchLaneDepth.Resolve(
                laneCount,
                runner._binding.PrefetchCount,
                configuredDepth: null);

            _lanes = new Lane[laneCount];
            for (int i = 0; i < laneCount; i++)
            {
                _lanes[i] = new Lane(this, laneDepth);
            }

            _epochTracker = new MappingEpochTracker(laneCount, runner._binding.EndpointName, runner._logger);
        }

        /// <summary>
        /// Resolves the fixed lane (R8.6 fixed-lane key hashing) for a message. The same key always maps to
        /// the same lane (fixed-lane affinity), so all messages sharing a key are processed sequentially by
        /// one lane worker.
        /// </summary>
        /// <remarks>
        /// The ordering key is resolved from the message headers via <see cref="OrderingKeyResolver.Resolve"/>
        /// using the configured key source (header name / correlation-id / keyless), then mapped to a lane
        /// index via <see cref="OrderingKeyResolver.ResolveLaneIndex"/>. Keyless messages fall back to
        /// round-robin over the arrival sequence — distributed across lanes without ordering guarantees.
        /// <para>
        /// C4 re-map detection (R8.12): if the message carries a <c>BW-MappingEpoch</c> header, the
        /// resolved epoch is observed by <see cref="MappingEpochTracker"/> for the target lane. An epoch
        /// change triggers a Warning log (opaque token only — S2). No header = no detection (D2).
        /// </para>
        /// <para>
        /// Any exception leaving this method is a message-specific fault; it must never carry the ordering
        /// key or a header value (S1/S2).
        /// </para>
        /// </remarks>
        internal int ResolveLaneIndex(InboundMessage message, long arrivalSequence)
        {
            // R8.6: resolve the ordering key from headers and map to a FIXED lane.
            // Key value is NOT logged or thrown (SEC S1/S2 discipline — ADR-026 §NIE WOLNO).
            // The raw key never leaves this method except to ResolveLaneIndex (hash) and, on a re-map
            // change, to MappingEpochTracker.Observe where it is immediately converted to an opaque token.
            // Enforced by OrderingSecurityTests.
            string? key = OrderingKeyResolver.Resolve(_ordering, message.Headers);
            int laneIndex = OrderingKeyResolver.ResolveLaneIndex(key, arrivalSequence, _lanes.Length);

            // C4 (R8.12): observe mapping epoch for the resolved lane — detect consistent-hash re-maps.
            // Resolving key once here satisfies PERF-2/SEC-dedup: the key lives in ONE place on this
            // guaranteed-order path and is never stored beyond this call (OpaqueToken on change only).
            // Non-allocating hot path: TryGetValue on Dictionary<string,string> + long.TryParse(string).
            // ToOpaqueToken is called only on the cold re-map-change path.
            if (message.Headers.TryGetValue(MappingEpochTracker.MappingEpochHeaderName, out string? epochStr)
                && long.TryParse(epochStr, out long epoch))
            {
                _epochTracker.Observe(laneIndex, epoch, key);
            }

            return laneIndex;
        }

        /// <summary>
        /// Hands off a message to the lane resolved by <see cref="ResolveLaneIndex"/> and with it ownership
        /// of credit release / disposal. Completes when the item is accepted by the lane channel (not when
        /// processing completes) — this is what enables cross-key parallelism while keeping per-lane FIFO.
        /// </summary>
        /// <remarks>
        /// Deliberately not <c>async</c>: it returns the channel writer's <see cref="ValueTask"/> directly so
        /// the synchronous-completion path allocates no state machine. Lane channels are bounded
        /// (<c>BoundedChannelFullMode.Wait</c>); when a lane is full the single reader stalls until a lane
        /// worker drains the head — transient backpressure, not a deadlock. Under hot-key skew this causes a
        /// brief cross-lane head-of-line delay. The bound is on message count only, NOT bytes.
        /// </remarks>
        internal ValueTask WriteAsync(int laneIndex, InboundMessage message, long arrivalSequence, long bodyLength)
            => _lanes[laneIndex].Channel.Writer
                .WriteAsync(new WorkItem(message, arrivalSequence, bodyLength), _cancellationToken);

        /// <summary>Limits the settlement calls of the lanes once the runner is stopping.</summary>
        internal SettlementBudget SettlementBudget => _settlementBudget;

        /// <summary>Completes all lane channels and awaits in-flight lane drain.</summary>
        internal async Task CompleteAsync()
        {
            foreach (Lane lane in _lanes)
            {
                lane.Channel.Writer.Complete();
            }

            await Task.WhenAll(Array.ConvertAll(_lanes, static l => l.Worker)).ConfigureAwait(false);
        }

        // Pause before each requeue of an abandoned lane while the endpoint keeps running.
        private static readonly TimeSpan DrainThrottle = TimeSpan.FromMilliseconds(100);

        // An abandoned lane that keeps draining reports its progress at Warning level every this many items.
        private const int DrainReportInterval = 100;

        private readonly record struct WorkItem(InboundMessage Message, long ArrivalSequence, long BodyLength);


        private sealed class Lane
        {
            private readonly OrderedDispatchStage _stage;

            // Per-lane terminator state: each lane runs its items sequentially, so one instance per lane is
            // safe and keeps allocation at O(laneCount), not O(messages) — ADR-003 (no per-message alloc).
            private readonly TerminatorState _terminatorState = new();

            // Per-lane poison contract (R8.12). Allocation is O(laneCount). State is per-head within
            // this lane — reset when the head MessageId changes or when a non-Nack outcome is received.
            private readonly PoisonContract _poisonContract;

            internal Lane(OrderedDispatchStage stage, int laneDepth)
            {
                _stage = stage;
                _poisonContract = new PoisonContract(
                    stage._runner._binding,
                    stage._runner._adapter,
                    stage._runner._logger);

                // BoundedChannelFullMode.Wait is the only correct mode: Drop* modes would lose messages,
                // breaking per-lane FIFO order and at-least-once delivery. The single reader stalls on
                // WriteAsync when the lane is full; a lane worker draining the head unblocks the reader
                // (workers run on Task.Run independently — no deadlock; see OrderedDispatchLaneDepth).
                Channel = System.Threading.Channels.Channel.CreateBounded<WorkItem>(
                    new BoundedChannelOptions(laneDepth)
                    {
                        FullMode = BoundedChannelFullMode.Wait,
                        SingleReader = true,
                        SingleWriter = true,
                    });
                Worker = Task.Run(RunAsync);
            }

            internal System.Threading.Channels.Channel<WorkItem> Channel { get; }
            internal Task Worker { get; }

            private async Task RunAsync()
            {
                ReceiveEndpointRunner runner = _stage._runner;
                CreditManager creditManager = _stage._creditManager;
                CancellationToken ct = _stage._cancellationToken;

                // Set when the lane stops before its writer completed: whatever is still queued is then drained.
                bool abandoned = false;

                try
                {
                    await foreach (WorkItem item in Channel.Reader.ReadAllAsync(CancellationToken.None)
                        .ConfigureAwait(false))
                    {
                        try
                        {
                            SettlementOutcome outcome = await runner.ProcessMessageAsync(
                                    item.Message, _terminatorState, item.ArrivalSequence, item.BodyLength, ct)
                                .ConfigureAwait(false);

                            // Delayed redelivery endpoint only: the stage settles a failed pipeline here, after the
                            // attempt's scope and span are gone. A message the poison contract would park on a Nack is
                            // never cycled through the levels (the stage returns Nack and the contract parks it).
                            if (runner._delayedRedeliveryStage is not null)
                            {
                                bool isPoison = _poisonContract.WouldParkOnNack(item.Message.MessageId);
                                outcome = await runner.ApplyStageAsync(
                                        item.Message, _terminatorState, outcome, isPoison, ct)
                                    .ConfigureAwait(false);

                                // The poison contract and the C3 loop below settle without any message-lost warning
                                // unless they park, so a stage outcome that loses the message is reported here: a Reject,
                                // or a Nack the contract would not park, on an endpoint with no dead-letter exchange.
                                if (!runner._binding.HasDeadLetterExchange
                                    && (outcome.Action == SettlementAction.Reject
                                        || (outcome.Action == SettlementAction.Nack && !isPoison)))
                                {
                                    runner.LogMessageLostNoDlx(runner._binding.EndpointName, item.Message.MessageId);
                                }
                            }

                            // Ordered path: delegate settlement + poison contract to PoisonContract.
                            // Returns true = advance (release); false = C3 head retained (do not advance).
                            //
                            // C3 invariant (ADR-026 §7): the lane MUST NOT advance to the next WorkItem
                            // until IsDurablyConfirmed == true. When HandleOutcomeAsync returns false
                            // (all park-retry attempts exhausted without confirmation), the lane loops
                            // here, retrying HandleOutcomeAsync on the SAME message until either:
                            //   (a) the park eventually succeeds (IsDurablyConfirmed == true) → advance; or
                            //   (b) cancellation is requested → the outer loop exits and the lane drains.
                            //
                            // Credit is NOT released in the C3 loop — it is released in the outer finally
                            // only after the loop exits. Broker re-delivery credits are not involved here
                            // because this is a park-retry loop (not a broker re-delivery cycle). The
                            // in-flight message is intentionally held: releasing credit prematurely would
                            // allow the reader to fetch the next message and enqueue it, at which point the
                            // lane would advance to it — violating the C3 head-of-line ordering guarantee.
                            bool advance;
                            using (SettlementBudget.Lease settlement = _stage.SettlementBudget.Start())
                            {
                                advance = await _poisonContract.HandleOutcomeAsync(
                                        outcome.Action, item.Message, runner._adapter, ct, settlement.Token)
                                    .ConfigureAwait(false);
                            }

                            // C3 loop: park failed — retry on the same head until confirmed or cancelled.
                            // A small delay prevents hot-spin when the park endpoint is persistently down
                            // and ParkDurablyAsync completes synchronously (e.g. in-memory test doubles).
                            while (!advance && !ct.IsCancellationRequested)
                            {
                                await Task.Delay(PoisonContract.C3RetryDelay, ct).ConfigureAwait(false);
                                using SettlementBudget.Lease settlement = _stage.SettlementBudget.Start();
                                advance = await _poisonContract.HandleOutcomeAsync(
                                        outcome.Action, item.Message, runner._adapter, ct, settlement.Token)
                                    .ConfigureAwait(false);
                            }
                        }
                        finally
                        {
                            creditManager.ReleaseInflight(1, item.BodyLength);

                            item.Message.Dispose();

                            BusStatus healthStatus = runner._flowController.CheckHealth(runner._binding.EndpointName);
                            if (healthStatus == BusStatus.Degraded)
                            {
                                runner.LogFlowControlDegraded(runner._binding.EndpointName);
                            }
                        }
                    }
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    // Shutdown (for example a cancelled C3 delay): not a fault, so no error entry.
                    abandoned = true;
                }
                catch (Exception ex)
                {
                    // Explicit handling: the fault is logged once, by type only (the message may carry header
                    // values), and the worker ends without rethrowing so CompleteAsync joins it cleanly and the
                    // runner neither logs the same failure again nor skips the rest of the shutdown.
                    runner.LogLaneWorkerFaulted(runner._binding.EndpointName, ex.GetType().Name);
                    abandoned = true;
                }

                if (abandoned)
                {
                    await DrainAbandonedAsync().ConfigureAwait(false);
                }
            }

            // Reads until the writer completes (CompleteAsync), so the single reader never blocks on a dead lane.
            // Every queued item is requeued to the broker, its credit released and its pooled buffer returned.
            // While the endpoint keeps running each requeue is throttled on the runner clock (the broker would
            // otherwise hand the messages straight back in a hot loop); once the runner is stopping there is no
            // delay, and the requeue is bounded by the settlement budget so shutdown cannot hang on the broker.
            private async Task DrainAbandonedAsync()
            {
                ReceiveEndpointRunner runner = _stage._runner;
                CreditManager creditManager = _stage._creditManager;
                CancellationToken ct = _stage._cancellationToken;
                string endpointName = runner._binding.EndpointName;
                int drained = 0;

                await foreach (WorkItem item in Channel.Reader.ReadAllAsync(CancellationToken.None)
                    .ConfigureAwait(false))
                {
                    try
                    {
                        if (!ct.IsCancellationRequested)
                        {
                            try
                            {
                                await Task.Delay(DrainThrottle, runner._timeProvider, ct).ConfigureAwait(false);
                            }
                            catch (OperationCanceledException) when (ct.IsCancellationRequested)
                            {
                                // The runner is stopping: requeue without waiting.
                            }
                        }

                        using SettlementBudget.Lease settlement = _stage.SettlementBudget.Start();
                        try
                        {
                            await runner._adapter.SettleAsync(SettlementAction.Requeue, item.Message, settlement.Token)
                                .ConfigureAwait(false);
                        }
                        catch (OperationCanceledException ex) when (settlement.Token.IsCancellationRequested)
                        {
                            // The budget elapsed while the broker call was pending: the broker redelivers it.
                            string discardedType = ex.GetType().Name;
                            runner.LogAbandonedLaneSettlementDiscarded(
                                endpointName, item.Message.MessageId, discardedType);
                        }
                        catch (Exception ex)
                        {
                            // Explicit handling: one failed requeue must not stop releasing the rest (the broker
                            // redelivers anyway). Only the exception type is logged, never its message.
                            runner.LogAbandonedLaneRequeueFailed(endpointName, ex.GetType().Name);
                        }
                    }
                    finally
                    {
                        try
                        {
                            creditManager.ReleaseInflight(1, item.BodyLength);
                        }
                        finally
                        {
                            item.Message.Dispose();
                        }
                    }

                    drained++;
                    if (drained % DrainReportInterval == 0)
                    {
                        runner.LogAbandonedLaneDraining(endpointName, drained);
                    }

                    BusStatus healthStatus = runner._flowController.CheckHealth(endpointName);
                    if (healthStatus == BusStatus.Degraded)
                    {
                        runner.LogFlowControlDegraded(endpointName);
                    }
                }

                if (drained > 0)
                {
                    runner.LogAbandonedLaneDrained(endpointName, drained);
                }
            }
        }
    }

    /// <summary>
    /// Limits how long the broker may take for a settlement once the runner is stopping, so bus shutdown stays bounded:
    /// <see cref="Budget"/> from the stop, or from the start of the settlement when its handler ends after the stop.
    /// Once a settlement has run out of time, the later ones are cancelled at once.
    /// </summary>
    private sealed class SettlementBudget : IDisposable
    {
        internal static readonly TimeSpan Budget = TimeSpan.FromSeconds(5);

        private readonly TimeProvider _timeProvider;
        private readonly CancellationToken _runnerToken;

        // Shared by the settlements that start before the stop, which is the hot path: no allocation there.
        private readonly CancellationTokenSource _cts;
        private readonly CancellationTokenRegistration _arm;
        private int _exhausted;

        internal SettlementBudget(TimeProvider timeProvider, CancellationToken runnerToken)
        {
            _timeProvider = timeProvider;
            _runnerToken = runnerToken;
            _cts = new CancellationTokenSource(Timeout.InfiniteTimeSpan, timeProvider);
            _arm = runnerToken.UnsafeRegister(
                static state => ((CancellationTokenSource)state!).CancelAfter(Budget),
                _cts);
        }

        internal Lease Start()
        {
            if (!_runnerToken.IsCancellationRequested)
                return new Lease(this, own: null, _cts.Token);

            if (Volatile.Read(ref _exhausted) != 0)
                return new Lease(this, own: null, new CancellationToken(canceled: true));

            CancellationTokenSource own = new(Budget, _timeProvider);
            return new Lease(this, own, own.Token);
        }

        public void Dispose()
        {
            // The registration goes first so the budget callback can no longer touch a disposed source.
            _arm.Dispose();
            _cts.Dispose();
        }

        internal readonly struct Lease(SettlementBudget budget, CancellationTokenSource? own, CancellationToken token)
            : IDisposable
        {
            internal CancellationToken Token => token;

            public void Dispose()
            {
                if (token.IsCancellationRequested)
                    Volatile.Write(ref budget._exhausted, 1);
                own?.Dispose();
            }
        }
    }

    [LoggerMessage(Level = LogLevel.Debug,
        Message = "Settlement {Action} of message {MessageId} on endpoint '{EndpointName}' did not complete " +
                  "within the shutdown budget ({ExceptionType}); the broker redelivers it.")]
    private partial void LogSequentialSettlementDiscarded(
        string endpointName, string messageId, SettlementAction action, string exceptionType);

    [LoggerMessage(Level = LogLevel.Error,
        Message = "Settlement {Action} of message {MessageId} on endpoint '{EndpointName}' failed ({ExceptionType}).")]
    private partial void LogSequentialSettlementFailed(
        string endpointName, string messageId, SettlementAction action, string exceptionType);

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "Requeue of a message queued on an abandoned ordered lane of endpoint '{EndpointName}' failed " +
                  "({ExceptionType}); the broker redelivers it.")]
    private partial void LogAbandonedLaneRequeueFailed(string endpointName, string exceptionType);

    [LoggerMessage(Level = LogLevel.Debug,
        Message = "Requeue of message {MessageId} queued on an abandoned ordered lane of endpoint '{EndpointName}' " +
                  "did not complete within the shutdown budget ({ExceptionType}); the broker redelivers it.")]
    private partial void LogAbandonedLaneSettlementDiscarded(string endpointName, string messageId, string exceptionType);

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "Abandoned ordered lane of endpoint '{EndpointName}' is still draining: {Count} queued " +
                  "message(s) released back to the broker so far.")]
    private partial void LogAbandonedLaneDraining(string endpointName, int count);

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "Abandoned ordered lane of endpoint '{EndpointName}' released {Count} queued message(s) " +
                  "back to the broker.")]
    private partial void LogAbandonedLaneDrained(string endpointName, int count);

    [LoggerMessage(Level = LogLevel.Error,
        Message = "Ordered lane worker faulted on endpoint '{EndpointName}' ({ExceptionType}). The lane has stopped.")]
    private partial void LogLaneWorkerFaulted(string endpointName, string exceptionType);

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "Draining the ordered lanes of endpoint '{EndpointName}' failed ({ExceptionType}).")]
    private partial void LogLaneDrainFaulted(string endpointName, string exceptionType);

    [LoggerMessage(Level = LogLevel.Information,
        Message = "Starting consume loop for endpoint '{EndpointName}' with {ConsumerCount} consumer(s).")]
    private partial void LogEndpointStarting(string endpointName, int consumerCount);

    [LoggerMessage(Level = LogLevel.Error,
        Message = "Error processing message {MessageId} on endpoint '{EndpointName}'.")]
    private partial void LogConsumerError(string endpointName, string messageId, Exception ex);

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "The stop of the bus interrupted the handler of message {MessageId} on endpoint '{EndpointName}' " +
                  "({ExceptionType}); the message is given back to the transport.")]
    private partial void LogConsumerInterruptedByStop(string endpointName, string messageId, string exceptionType);

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "Stopping the consume activity of message {MessageId} (correlation {CorrelationId}) on endpoint " +
                  "'{EndpointName}' failed ({ExceptionType}); the settlement continues.")]
    private partial void LogConsumeActivityStopFailed(
        string endpointName, Guid messageId, Guid? correlationId, string exceptionType);

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "Error settling message {MessageId} on endpoint '{EndpointName}' with action {Action}.")]
    private partial void LogSettlementError(string endpointName, string messageId, SettlementAction action, Exception ex);

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "Flow control degraded on endpoint '{EndpointName}' — approaching capacity.")]
    private partial void LogFlowControlDegraded(string endpointName);

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "Deserialization failed for message {MessageId} on endpoint '{EndpointName}' — trying next consumer.")]
    private partial void LogDeserializationFailed(string endpointName, string messageId, Exception ex);

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "No consumer matched message {MessageId} on endpoint '{EndpointName}' — message will be rejected.")]
    private partial void LogNoConsumerMatched(string endpointName, string messageId);

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "No routing-key pattern matched and no catch-all consumer on endpoint '{EndpointName}' " +
                  "for message {MessageId} — message left undispatched.")]
    private partial void LogNoRoutingKeyMatch(string endpointName, string messageId);

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "Ambiguous routing-key match (unresolvable specificity tie) on endpoint '{EndpointName}' " +
                  "for message {MessageId} — first-registered consumer selected.")]
    private partial void LogAmbiguousRoutingKeyMatch(string endpointName, string messageId);

    [LoggerMessage(Level = LogLevel.Debug,
        Message = "Consume loop cancelled for endpoint '{EndpointName}'.")]
    private partial void LogConsumeLoopCancelled(string endpointName);

    [LoggerMessage(Level = LogLevel.Error,
        Message = "Consume loop faulted for endpoint '{EndpointName}'. The endpoint has stopped consuming.")]
    private partial void LogConsumeLoopFaulted(string endpointName, Exception ex);

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "Message {MessageId} on endpoint '{EndpointName}' faulted before handoff ({ExceptionType}) " +
                  "and was negatively acknowledged; the consume loop continues " +
                  "({ConsecutiveFaults}/{MaxConsecutiveFaults} consecutive).")]
    private partial void LogHandoffFaultContinuing(
        string endpointName, string messageId, string exceptionType, int consecutiveFaults, int maxConsecutiveFaults);

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "Message {MessageId} on endpoint '{EndpointName}' was negatively acknowledged with no " +
                  "dead-letter destination configured — depending on the transport it is discarded or " +
                  "redelivered later. Consider configuring a dead-letter destination or RetryCount.")]
    private partial void LogMessageLostNoDlx(string endpointName, string messageId);

    // Layer 3 (type-less dispatch) loggers — adhere to ADR-030 §Security: no raw routing-key or
    // payload content in any message; only endpoint name + message id (+ sanitised type name).

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "Type-less payload for message {MessageId} on endpoint '{EndpointName}' " +
                  "exceeds the maximum allowed size — delivery falls through without deserialization.")]
    private partial void LogUntypedPayloadTooLarge(string endpointName, string messageId);

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "Type-less deserialization rejected ({ExceptionType}) for message {MessageId} " +
                  "on endpoint '{EndpointName}' — delivery falls through.")]
    private partial void LogUntypedDeserializationFailed(string endpointName, string messageId, string exceptionType);
}
