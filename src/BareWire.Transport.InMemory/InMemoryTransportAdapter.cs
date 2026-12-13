using System.Collections.Frozen;
using System.Collections.Immutable;
using System.Diagnostics.Metrics;
using System.Threading.Channels;
using BareWire.Abstractions;
using BareWire.Abstractions.Configuration;
using BareWire.Abstractions.Exceptions;
using BareWire.Abstractions.Topology;
using BareWire.Abstractions.Transport;
using BareWire.Transport.InMemory.Internal;
using BareWire.Transport.InMemory.Topology;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace BareWire.Transport.InMemory;

/// <summary>
/// In-memory transport adapter. At construction it interprets the configured
/// <see cref="InMemoryTransportOptions.Topology"/> (plus receive-endpoint queue names and per-type
/// exchange mappings) into a sealed <see cref="Registry"/> — an invalid configuration throws
/// <see cref="BareWireConfigurationException"/> here, at bus build time, rather than on the wire. An
/// exchange type or queue argument the in-memory transport does not support throws
/// <see cref="BareWireTransportException"/> at the same point, and so does a receive endpoint declaring
/// <see cref="TransportAffinity.ConsistentHash"/> (as a <see cref="BareWireConfigurationException"/>).
/// Once built, the topology is frozen: <see cref="DeployTopologyAsync"/> accepts only the same declaration
/// (idempotent no-op) and rejects any other one, and <see cref="ConsumeAsync"/> refuses to start on an
/// undeclared queue. <see cref="SendBatchAsync"/> accepts a batch of outbound messages per its own
/// remarks. <see cref="SettleAsync"/> fully mirrors RabbitMQ's settlement map — <c>Ack</c>, <c>Nack</c>,
/// <c>Reject</c>, and <c>Requeue</c> (with a redelivery limit falling back to dead-lettering) are always
/// available; <c>Defer</c> throws <see cref="NotSupportedException"/> unless
/// <see cref="InMemoryTransportOptions.DeferEnabled"/> is on, in which case it schedules a delayed
/// redelivery instead. Also implements <see cref="INativeMessageScheduler"/> unconditionally (see
/// <see cref="ScheduleAsync"/>), so <c>BareWire.Saga</c>'s <c>SchedulingStrategy.Auto</c> schedules saga
/// timeouts through this adapter's own scheduler instead of a strategy that would deploy topology at
/// runtime, and <see cref="IGracefulDrainTransport"/>, letting the bus wait — bounded by a timeout and a
/// cancellation token — for every queue with an active consumer to empty before that consumer is
/// cancelled during a graceful shutdown. Registered as an <see cref="ITransportAdapter"/> DI singleton by
/// <c>AddBareWireInMemory</c>.
/// </summary>
internal sealed class InMemoryTransportAdapter
    : ITransportAdapter, INativeMessageScheduler, IGracefulDrainTransport, ITransportHealthSource,
      IDelayedRedeliveryTransport, IDisposable, IAsyncDisposable
{
    /// <summary>
    /// The interval <see cref="DrainAsync"/> polls at while waiting for every active queue to drain. A
    /// fixed, non-configurable constant — small enough to keep the drain's tail latency low, large enough
    /// to keep polling cost negligible against the two counters it checks (a queue's occupancy and the
    /// delivery map's disposed-unsettled entries).
    /// </summary>
    internal static readonly TimeSpan DrainPollInterval = TimeSpan.FromMilliseconds(10);

    private readonly FrozenDictionary<string, SemaphoreSlim> _singleActiveGates;
    private readonly InMemoryConsumeDiagnostics _diagnostics;
    private readonly InMemorySendDiagnostics _sendDiagnostics;
    private readonly InMemorySender _sender;
    private readonly InMemorySettlement _settlement;
    private readonly InMemoryDeferScheduler? _deferScheduler;
    private readonly InMemoryDeferScheduler _delayedRedeliveryScheduler;
    private readonly InMemoryMessageScheduler _messageScheduler;
    private readonly TimeProvider _timeProvider;

    // This adapter's single instrument owner (see InMemoryTransportMetrics) and the broker's queues it
    // was built from — read once, right after AttachRegistry, so every declared queue already exists.
    // Kept as fields for later collaborators (gauges, health) that read the same queue set.
    private readonly InMemoryTransportMetrics _metrics;
    private readonly ImmutableArray<InMemoryQueue> _queues;

    // Owns every latch-episode and health-transition log/metric derived from this adapter's queues; see
    // InMemoryQueueDiagnostics. Registered as every queue's latch observer in the constructor.
    private readonly InMemoryQueueDiagnostics _queueDiagnostics;

    // Never disposed: a runner's finally block may still observe it after shutdown. A cancellation token
    // source without a timer holds no unmanaged resource.
    private readonly CancellationTokenSource _shutdown = new();
    private int _disposed;

    /// <param name="options">The transport options the adapter was configured with.</param>
    /// <param name="broker">The container-scoped broker owning the queues.</param>
    /// <param name="logger">An optional logger; defaults to a no-op logger.</param>
    /// <param name="meter">An optional meter for the consume- and send-path counters; no instruments when omitted.</param>
    /// <param name="timeProvider">
    /// An optional time source used to throttle settlement-drop logs (and, once implemented, deferred
    /// redelivery). Defaults to <see cref="TimeProvider.System"/>.
    /// </param>
    /// <param name="bufferPoolObserver">
    /// An optional test hook notified of every rent and return this adapter's own buffer pool
    /// (<see cref="BufferPool"/>) performs. <see langword="null"/> in production.
    /// </param>
    /// <param name="maxPendingScheduled">
    /// The cap on the number of native-scheduled messages (see <see cref="ScheduleAsync"/>) held pending
    /// at once. Defaults to <see cref="InMemoryMessageScheduler.DefaultMaxPending"/>; a test hook — there
    /// is no public option for it (see the package README's "Scheduled delivery" section).
    /// </param>
    /// <param name="replies">
    /// The reply registry shared with the request client factory. Defaults to a private instance, which is
    /// what a directly constructed adapter (without the dependency injection container) uses.
    /// </param>
    /// <remarks>
    /// An explicit constructor, not a primary one: <see cref="Registry"/> and the send-path collaborators
    /// built from it (<see cref="Router"/>, the sender) must be assigned in the constructor BODY, after
    /// <see cref="Registry"/> itself — a primary constructor's field/property initializers cannot
    /// reference another instance member being initialized in the same constructor.
    /// </remarks>
    internal InMemoryTransportAdapter(
        InMemoryTransportOptions options,
        InMemoryBroker broker,
        ILogger<InMemoryTransportAdapter>? logger = null,
        Meter? meter = null,
        TimeProvider? timeProvider = null,
        IInMemoryBufferPoolObserver? bufferPoolObserver = null,
        int maxPendingScheduled = InMemoryMessageScheduler.DefaultMaxPending,
        InMemoryReplyRegistry? replies = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(broker);

        // Always bounded, whatever Validate() did or did not run: the sentinel 0 ("unbounded", the Defer
        // path) must never reach the delayed-redelivery scheduler.
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(options.MaxPendingDelayedRedeliveries);

        ILogger effectiveLogger = logger ?? (ILogger)NullLogger<InMemoryTransportAdapter>.Instance;
        _timeProvider = timeProvider ?? TimeProvider.System;

        // Built first, so an unsupported affinity fails before the topology registry is built.
        _singleActiveGates = BuildSingleActiveGates(options);
        BufferPool = new InMemoryBufferPool(bufferPoolObserver);
        Replies = replies ?? new InMemoryReplyRegistry(NullLogger<InMemoryReplyRegistry>.Instance);

        Options = options;
        Broker = broker;
        Registry = AttachRegistry(broker, InMemoryTopologyInterpreter.BuildRegistry(options));
        InFlight = new InMemoryDeliveryMap();

        // The broker's queues exist only once AttachRegistry above has run. InMemoryTransportMetrics is
        // this adapter's single instrument owner, built once here and shared by every collaborator below —
        // no other type in this package creates an instrument of its own.
        _queues = broker.Queues;
        _metrics = new InMemoryTransportMetrics(meter, _queues);

        // Every queue's latch observer, wired here so every latch episode from this point on — including
        // one triggered by a message sent moments after construction — is observed.
        _queueDiagnostics = new InMemoryQueueDiagnostics(effectiveLogger, _queues, _metrics, _timeProvider);
        foreach (InMemoryQueue queue in _queues)
        {
            queue.SetLatchObserver(_queueDiagnostics);
        }

        _diagnostics = new InMemoryConsumeDiagnostics(effectiveLogger, _metrics, _timeProvider);
        Router = new InMemoryRouter(Registry, options, new DelegatingLogger<InMemoryRouter>(effectiveLogger), _metrics);
        _sendDiagnostics = new InMemorySendDiagnostics(effectiveLogger, Registry, _metrics);
        _sender = new InMemorySender(broker, Router, options, _sendDiagnostics, IsClosed, BufferPool, Replies);
        _deferScheduler = options.DeferEnabled
            ? new InMemoryDeferScheduler(_timeProvider, BufferPool, _diagnostics)
            : null;
        _delayedRedeliveryScheduler = new InMemoryDeferScheduler(
            options.DelayedRedeliveryTimeProvider ?? _timeProvider,
            BufferPool,
            _diagnostics,
            options.MaxPendingDelayedRedeliveries);
        _settlement = new InMemorySettlement(options, Registry, broker, Router, BufferPool, _deferScheduler, _diagnostics);
        _messageScheduler = new InMemoryMessageScheduler(
            _timeProvider, BufferPool, Router, _sender, options,
            new DelegatingLogger<InMemoryMessageScheduler>(effectiveLogger), _shutdown.Token, maxPendingScheduled);
    }

    /// <inheritdoc />
    public string TransportName => "InMemory";

    /// <inheritdoc />
    /// <remarks>
    /// Always <see cref="TransportCapabilities.NativeScheduling"/>: this adapter implements
    /// <see cref="INativeMessageScheduler"/> unconditionally, so <c>BareWire.Saga</c>'s
    /// <c>SchedulingStrategy.Auto</c> selects the native schedule provider for the in-memory transport
    /// instead of one that would call <see cref="DeployTopologyAsync"/> at runtime — see
    /// <see cref="ScheduleAsync"/> for what "native" means on an in-memory, single-process transport. Also
    /// <see cref="TransportCapabilities.DelayedRedelivery"/>, always on: see <see cref="RedeliverAsync"/>.
    /// </remarks>
    public TransportCapabilities Capabilities =>
        TransportCapabilities.NativeScheduling | TransportCapabilities.DelayedRedelivery;

    /// <inheritdoc />
    /// <remarks>
    /// Reports every declared queue's health independently — <see cref="BusStatus.Degraded"/> once its
    /// occupancy reaches at least 90% of its capacity, <see cref="BusStatus.Healthy"/> otherwise — with the
    /// aggregate status being the worst of the per-queue ones. Every read is a <see cref="Volatile"/> read
    /// of a plain counter (<see cref="InMemoryQueue.Occupancy"/>, <see cref="InMemoryQueue.Capacity"/>):
    /// no lock, no channel-count read, no dictionary enumeration. Each queue's health TRANSITION is also
    /// reported to <see cref="_queueDiagnostics"/> for its own, separately-hysteresed logging — see
    /// <see cref="InMemoryQueueDiagnostics.ReportHealth"/> — but the status returned HERE is always exact,
    /// with no hysteresis of its own.
    /// </remarks>
    public BusHealthStatus GetHealth()
    {
        var endpoints = new List<EndpointHealthStatus>(_queues.Length);
        BusStatus aggregate = BusStatus.Healthy;
        int degradedCount = 0;

        foreach (InMemoryQueue queue in _queues)
        {
            int occupancy = queue.Occupancy;
            int capacity = queue.Capacity;
            BusStatus status = (long)occupancy * 10 >= (long)capacity * 9 ? BusStatus.Degraded : BusStatus.Healthy;
            if (status == BusStatus.Degraded)
            {
                degradedCount++;
                aggregate = BusStatus.Degraded;
            }

            endpoints.Add(new EndpointHealthStatus(queue.Name, status, $"occupancy {occupancy} of {capacity}"));
            _queueDiagnostics.ReportHealth(queue, occupancy, capacity);
        }

        // The delayed-redelivery limit is reported only once it is nearly exhausted (90% or more pending),
        // so a healthy adapter still lists exactly its queues.
        int redeliveryLimit = Options.MaxPendingDelayedRedeliveries;
        int redeliveryPending = redeliveryLimit - _delayedRedeliveryScheduler.AvailablePendingCapacity;
        bool redeliveryDegraded = (long)redeliveryPending * 10 >= (long)redeliveryLimit * 9;
        if (redeliveryDegraded)
        {
            aggregate = BusStatus.Degraded;
            endpoints.Add(new EndpointHealthStatus(
                "delayed-redelivery", BusStatus.Degraded, $"pending {redeliveryPending} of {redeliveryLimit}"));
        }

        string description = aggregate == BusStatus.Healthy
            ? "All in-memory queues are below 90% of capacity."
            : degradedCount == 0
                ? "The delayed-redelivery limit is at or above 90% of capacity."
                : $"{degradedCount} in-memory queue(s) at or above 90% of capacity."
                    + (redeliveryDegraded ? " The delayed-redelivery limit is at or above 90% of capacity." : string.Empty);

        return new BusHealthStatus(aggregate, description, endpoints);
    }

    internal InMemoryTransportOptions Options { get; }

    internal InMemoryBroker Broker { get; }

    /// <summary>
    /// Gets the sealed topology registry built from <see cref="Options"/> at construction time. Never
    /// mutated afterwards — see <see cref="InMemoryTopologyInterpreter.BuildRegistry"/>. Attached to
    /// <see cref="Broker"/> immediately after it is built, so the broker's queues exist by the time
    /// construction completes.
    /// </summary>
    internal ExchangeRegistry Registry { get; }

    /// <summary>
    /// Gets the router the send path resolves target queues with, built from <see cref="Registry"/> at
    /// construction time. Exposed for tests; the send path never needs to look it up elsewhere.
    /// </summary>
    internal InMemoryRouter Router { get; }

    /// <summary>
    /// Gets the deliveries handed to consumers and not settled yet. Settlement, the shutdown sweep, and
    /// each runner's cleanup claim entries from it; see <see cref="TryTakeInFlight"/>.
    /// </summary>
    internal InMemoryDeliveryMap InFlight { get; }

    /// <summary>
    /// Gets the single choke point every rent and return this adapter performs on its own behalf —
    /// settlement copies and each consume runner's requeue-on-abandon copies — goes through. One instance
    /// per adapter; a buffer handed to an <see cref="InboundMessage"/> is returned by that message's own
    /// <see cref="InboundMessage.Dispose"/> without going through this pool.
    /// </summary>
    internal InMemoryBufferPool BufferPool { get; }

    /// <summary>
    /// Gets the reply registry the send path consults before routing. Shared with the request client factory
    /// when the adapter is built by the dependency injection container; a private instance otherwise.
    /// </summary>
    internal InMemoryReplyRegistry Replies { get; }

    /// <summary>Gets the number of unsettled deliveries dropped because the adapter shut down.</summary>
    internal long DroppedOnShutdownCount => _diagnostics.DroppedOnShutdownCount;

    /// <summary>Gets the total number of rejected copies/messages recorded by the send path so far.</summary>
    internal long SendRejectedCount => _sendDiagnostics.RejectedCount;

    /// <summary>
    /// Gets the number of deliveries dropped because the consumer disposed their messages without settling
    /// them, so their bodies could not be requeued.
    /// </summary>
    internal long DisposedUnsettledCount => _diagnostics.DisposedUnsettledCount;

    /// <summary>Gets the number of deliveries dropped during settlement for <paramref name="reason"/>.</summary>
    internal long SettlementDroppedCount(SettlementDropReason reason) => _diagnostics.SettlementDroppedCount(reason);

    /// <summary>
    /// Gets the number of deferred redeliveries currently pending — scheduled by a <c>Defer</c> settlement
    /// and not yet written back or dropped. Always zero when <see cref="InMemoryTransportOptions.DeferEnabled"/>
    /// is off. A test hook.
    /// </summary>
    internal int PendingDeferCount => _deferScheduler?.PendingCount ?? 0;

    /// <summary>
    /// Gets the number of delayed redeliveries (see <see cref="RedeliverAsync"/>) currently pending —
    /// scheduled and not yet written back or dropped. A test hook.
    /// </summary>
    internal int PendingDelayedRedeliveryCount => _delayedRedeliveryScheduler.PendingCount;

    /// <summary>
    /// Gets the number of pending-redelivery places currently free (the limit when nothing is pending). A
    /// test hook.
    /// </summary>
    internal int AvailableDelayedRedeliveryCapacity => _delayedRedeliveryScheduler.AvailablePendingCapacity;

    /// <summary>
    /// Gets how many times the delayed-redelivery scheduler swallowed a permit-precondition violation. A
    /// test hook; always zero in a correct run.
    /// </summary>
    internal int DelayedRedeliveryPermitInvariantViolationCount => _delayedRedeliveryScheduler.PermitInvariantViolationCount;

    /// <summary>
    /// Gets the clock the delayed-redelivery scheduler really arms its timers with (read from the scheduler,
    /// not from a stored copy). A test hook.
    /// </summary>
    internal TimeProvider DelayedRedeliveryTimeProvider => _delayedRedeliveryScheduler.TimeProvider;

    /// <summary>
    /// Gets the factory that builds the header set of a delayed-redelivery copy. A test hook: tests replace
    /// it with a throwing delegate to drive the requeue path. Init-only, so it is fixed at construction and
    /// never mutable on the dependency injection singleton.
    /// </summary>
    internal Func<InMemoryHeaderSet, int, int, InMemoryHeaderSet> DelayedRedeliveryHeadersFactory { get; init; }
        = InMemoryHeaderSet.CreateDelayedRedeliveryCopy;

    /// <summary>
    /// Gets the number of native-scheduled messages (see <see cref="ScheduleAsync"/>) currently pending —
    /// scheduled and not yet delivered, cancelled, or dropped. A test hook.
    /// </summary>
    internal int PendingScheduledCount => _messageScheduler.PendingCount;

    /// <summary>
    /// Gets the number of fired scheduled messages whose delivery was not confirmed — never retried; see
    /// <see cref="ScheduleAsync"/>'s remarks. A test hook.
    /// </summary>
    internal long ScheduledDeliveryFailedCount => _messageScheduler.DeliveryFailedCount;

    /// <summary>
    /// Gets the number of undelivered messages dropped from queues after they were closed by
    /// <see cref="Dispose"/>. A test hook.
    /// </summary>
    internal long DrainDroppedCount => _diagnostics.DrainDroppedCount;

    /// <summary>
    /// Gets or sets how long a stopping consume call waits for the deliveries it handed out to be settled
    /// before it requeues them. Read when <see cref="ConsumeAsync"/> is called. A test hook; the default is
    /// <see cref="InMemorySettlementDrain.Budget"/>.
    /// </summary>
    internal TimeSpan SettlementBudget { get; set; } = InMemorySettlementDrain.Budget;

    /// <summary>
    /// Gets or sets the observer a consume call's cleanup notifies after it claimed an unsettled delivery
    /// for requeueing. Read when <see cref="ConsumeAsync"/> is called. A test hook; <see langword="null"/>
    /// in production.
    /// </summary>
    internal IInMemoryRequeueClaimObserver? RequeueClaimObserver { get; set; }

    /// <summary>
    /// Gets the number of metric or logger calls from this adapter's queue latch-episode/health
    /// diagnostics collaborator (<see cref="InMemoryQueueDiagnostics"/>) that threw and were suppressed. A
    /// test hook.
    /// </summary>
    internal long QueueDiagnosticsLogFailureCount => _queueDiagnostics.LogFailureCount;

    /// <summary>
    /// Gets the number of logger calls from this adapter's native-scheduled-delivery collaborator
    /// (<see cref="InMemoryMessageScheduler"/>) that threw and were suppressed. A test hook.
    /// </summary>
    internal long ScheduledDeliveryLogFailureCount => _messageScheduler.LogFailureCount;

    /// <summary>
    /// Gets this adapter's time source — the one actually driving defer timers and drain polling. A
    /// test hook proving that <c>AddBareWireInMemory</c> never resolves <see cref="TimeProvider"/> from
    /// the dependency injection container (see the remarks on <c>ServiceCollectionExtensions.AddBareWireInMemory</c>):
    /// even with a <see cref="TimeProvider"/> registered elsewhere in the same container, this property
    /// still reports <see cref="TimeProvider.System"/> unless a caller passed one explicitly to the
    /// constructor.
    /// </summary>
    internal TimeProvider EffectiveTimeProvider => _timeProvider;

    private static ExchangeRegistry AttachRegistry(InMemoryBroker broker, ExchangeRegistry registry)
    {
        broker.AttachRegistry(registry);
        return registry;
    }

    private static FrozenDictionary<string, SemaphoreSlim> BuildSingleActiveGates(InMemoryTransportOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        var gates = new Dictionary<string, SemaphoreSlim>(StringComparer.Ordinal);
        foreach (Configuration.InMemoryEndpointConfiguration endpoint in options.EndpointConfigurations)
        {
            TransportAffinity affinity = endpoint.Ordering?.TransportAffinity_ ?? TransportAffinity.None;
            if (affinity == TransportAffinity.ConsistentHash)
            {
                throw new BareWireConfigurationException(
                    optionName: "TransportAffinity",
                    optionValue: $"ConsistentHash (receive endpoint '{endpoint.QueueName}')",
                    expectedValue: "None or SingleActiveConsumer — the in-memory transport has no consistent-hash exchange");
            }

            if (affinity == TransportAffinity.SingleActiveConsumer && !gates.ContainsKey(endpoint.QueueName))
            {
                gates.Add(endpoint.QueueName, new SemaphoreSlim(1, 1));
            }
        }

        return gates.ToFrozenDictionary(StringComparer.Ordinal);
    }

    private bool IsClosed() => Volatile.Read(ref _disposed) != 0;

    /// <inheritdoc />
    /// <remarks>
    /// <para>
    /// Every message in <paramref name="messages"/> is validated and routed independently: a rejection of
    /// one message (an unresolved exchange, an oversized body, an unroutable routing key with
    /// <see cref="InMemoryTransportOptions.GuaranteedRouting"/> enabled, or a full destination queue)
    /// never affects the others, and every element gets exactly one <see cref="SendResult"/>, in the same
    /// order. <see cref="SendResult.IsConfirmed"/> means a copy of the body reached every one of that
    /// message's target queues — an admission signal, not a durability guarantee (in-memory delivery is
    /// explicitly at-most-once; see the project README). A fan-out message accepted by only some of its
    /// target queues is reported as <see langword="false"/> overall; the copies that WERE accepted stay
    /// accepted. The specific rejection reason is never returned to the caller — it is only observable
    /// through this adapter's logs and metrics, aggregated and throttled, never logged per message.
    /// </para>
    /// <para>
    /// The call waits at most once, for at most <see cref="InMemoryTransportOptions.SendTimeout"/>, no
    /// matter how many messages or target queues in the batch are full — every full queue reached before
    /// that one wait is spent is retried within the same shared budget; every one reached afterwards is
    /// rejected immediately, without waiting. This adapter creates no <see cref="CancellationTokenSource"/>
    /// for either path: the wait's timeout is a parameter of the target queue's own wait (backed by that
    /// queue's <see cref="TimeProvider"/>), so the cost of that one wait — a timer, a promise, and a
    /// queued waiter, roughly 900-975 bytes — is paid by the queue, at most once per call, and only when a
    /// target queue is actually saturated; it is a real cost, not a free one, simply not one this method
    /// incurs directly.
    /// </para>
    /// <para>
    /// Cancelling <paramref name="cancellationToken"/> while the call's one wait is in flight never
    /// throws <see cref="OperationCanceledException"/> from this method: the message that was waiting,
    /// its still-pending target queues, and every later message in the batch are reported as not
    /// confirmed, and the call returns normally. A token already cancelled before any message is
    /// processed DOES throw — see below.
    /// </para>
    /// <para>
    /// Once this adapter is disposed, every queue is closed: a call already waiting for room on a target
    /// queue is woken immediately and reports <see langword="false"/> with reason <c>closed</c> instead of
    /// waiting out the rest of <see cref="InMemoryTransportOptions.SendTimeout"/>, and so does this call —
    /// and any later message of a call already in flight — instead of throwing
    /// <see cref="ObjectDisposedException"/>. A copy that races disposal and reaches a queue's channel a
    /// moment too late is dropped by that queue on arrival: its buffer is returned to <see cref="BufferPool"/>
    /// and its slot released, the same way as every other delivery <see cref="Dispose"/> drops.
    /// </para>
    /// </remarks>
    /// <exception cref="ArgumentNullException">
    /// <paramref name="messages"/>, or one of its elements, is <see langword="null"/>.
    /// </exception>
    /// <exception cref="OperationCanceledException">
    /// <paramref name="cancellationToken"/> was already cancelled before any message was processed.
    /// </exception>
    public Task<IReadOnlyList<SendResult>> SendBatchAsync(
        IReadOnlyList<OutboundMessage> messages,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(messages);
        for (int i = 0; i < messages.Count; i++)
        {
            if (messages[i] is null)
            {
                throw new ArgumentNullException(nameof(messages), $"The message at index {i} is null.");
            }
        }

        cancellationToken.ThrowIfCancellationRequested();

        return messages.Count == 0
            ? Task.FromResult<IReadOnlyList<SendResult>>(Array.Empty<SendResult>())
            : _sender.SendAsync(messages, cancellationToken);
    }

    /// <inheritdoc />
    /// <remarks>
    /// <para>
    /// Arguments are validated eagerly, before the first element is requested. Each call starts its own
    /// runner reading the queue in FIFO order; with several consumers on one queue, or concurrent
    /// processing in the consume loop, processing order is not guaranteed (as with RabbitMQ and a
    /// prefetch greater than one). Every delivery handed out is tracked by its
    /// <see cref="InboundMessage.DeliveryTag"/> (unique within this adapter) until it is settled. The
    /// message owns its pooled buffer.
    /// </para>
    /// <para>
    /// When the enumeration ends — normally, by cancellation, or because the consume loop stops iterating
    /// — the deliveries this call handed out and nobody settled go back to the head of the queue as
    /// redeliveries (a copy of the body, so the original message stays valid); when the adapter is being
    /// disposed they are dropped instead, releasing their queue slots, with a warning log and a counter.
    /// A message still being processed at that moment may therefore be delivered again (at-least-once);
    /// a late settlement of the original is a no-op.
    /// </para>
    /// <para>
    /// A receive endpoint declaring <see cref="TransportAffinity.SingleActiveConsumer"/> gets at most one
    /// active runner for its queue in this process; further calls wait in standby and take over, starting
    /// with the requeued deliveries, when the active one ends. Only the endpoint's declared affinity enables
    /// this — a queue argument alone does not.
    /// </para>
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="flowControl"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentOutOfRangeException">
    /// <c>flowControl.MaxInFlightMessages</c> or <c>flowControl.InternalQueueCapacity</c> is not positive, or
    /// <c>flowControl.FullMode</c> is not <see cref="BoundedChannelFullMode.Wait"/>. Checked before the queue lookup.
    /// </exception>
    /// <exception cref="ObjectDisposedException">The adapter has been disposed.</exception>
    /// <exception cref="BareWireConfigurationException">
    /// Thrown when <paramref name="endpointName"/> names a queue that is neither declared nor
    /// auto-declared in <see cref="Registry"/> — the in-memory transport never creates a queue from
    /// inbound traffic.
    /// </exception>
    public IAsyncEnumerable<InboundMessage> ConsumeAsync(
        string endpointName,
        FlowControlOptions flowControl,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(endpointName);
        ArgumentNullException.ThrowIfNull(flowControl);
        ValidateFlowControl(flowControl);
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

        if (!Registry.ContainsQueue(endpointName) || !Broker.TryGetQueue(endpointName, out InMemoryQueue? queue))
        {
            throw new BareWireConfigurationException(
                optionName: "ReceiveEndpoint",
                optionValue: endpointName,
                expectedValue: "a queue declared via ConfigureTopology, or AutoDeclareEndpointQueues() enabled");
        }

        _singleActiveGates.TryGetValue(endpointName, out SemaphoreSlim? gate);
        var runner = new InMemoryQueueRunner(
            queue, InFlight, gate, _diagnostics, BufferPool, _shutdown.Token, SettlementBudget,
            flowControl.IsCallerProcessing, _timeProvider, RequeueClaimObserver);
        return runner.RunAsync(cancellationToken);
    }

    /// <summary>
    /// Rejects flow-control options the other transports reject, so the contract is the same everywhere.
    /// </summary>
    /// <remarks>
    /// The in-memory transport buffers in the broker's queue and uses none of
    /// <see cref="FlowControlOptions.FullMode"/>, <see cref="FlowControlOptions.InternalQueueCapacity"/> or
    /// <see cref="FlowControlOptions.MaxInFlightMessages"/>.
    /// The check keeps the behavior consistent: a <c>Drop*</c> mode would let a full buffer discard a
    /// delivered message instead of applying back-pressure.
    /// </remarks>
    private static void ValidateFlowControl(FlowControlOptions flowControl)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(flowControl.MaxInFlightMessages);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(flowControl.InternalQueueCapacity);

        if (flowControl.FullMode != BoundedChannelFullMode.Wait)
        {
            throw new ArgumentOutOfRangeException(
                nameof(flowControl),
                flowControl.FullMode,
                "In-memory consumers support only BoundedChannelFullMode.Wait.");
        }
    }

    /// <summary>
    /// Claims the in-flight entry of <paramref name="message"/>, removing it from <see cref="InFlight"/>.
    /// The minimal lookup settlement builds on.
    /// </summary>
    /// <remarks>
    /// <see cref="SettleAsync"/> validates its arguments and its settlement action — a null message, an
    /// unknown <see cref="SettlementAction"/> value, or <c>Defer</c> without
    /// <see cref="InMemoryTransportOptions.DeferEnabled"/> — BEFORE calling this method, so a rejected
    /// settlement call never claims the entry: the delivery stays in flight and can still be settled by
    /// another (valid) call, or reclaimed later by the runner's own cleanup or the shutdown sweep. Once a
    /// call reaches this method its action is known-valid, and this is the first potentially-failing step
    /// — settlement never checks the caller's cancellation token, here or anywhere else, because it never
    /// waits for anything. A <see langword="false"/> result means the delivery was already requeued or
    /// dropped by its runner's cleanup or the shutdown sweep: settlement is then a no-op (no slot release,
    /// no buffer access). The message owns its buffer: an acknowledgement never touches it, and any path
    /// that puts the delivery back on a queue copies the body.
    /// </remarks>
    /// <param name="message">The inbound message being settled.</param>
    /// <param name="entry">The claimed entry, when found.</param>
    /// <exception cref="ArgumentNullException"><paramref name="message"/> is <see langword="null"/>.</exception>
    internal bool TryTakeInFlight(InboundMessage message, out InFlightDelivery entry)
    {
        ArgumentNullException.ThrowIfNull(message);
        return InFlight.TryTake(message.DeliveryTag, out entry);
    }

    /// <inheritdoc />
    /// <remarks>
    /// <para>
    /// Waits only for queues with an active consumer (<see cref="InMemoryQueue.HasActiveConsumer"/>) to
    /// reach zero <see cref="InMemoryQueue.Occupancy"/> — a dead-letter queue, or any other queue nobody
    /// is currently consuming from, is skipped, because nothing would ever drain it. The set of active
    /// queues is re-evaluated on every poll, not fixed at the start of the call. A delivery a consumer
    /// disposed without settling it — its buffer already back in the pool — is claimed and its slot
    /// released on every iteration (see <see cref="SweepReleasedByConsumer"/>), so it never strands the
    /// drain until the timeout the way it would if only a runner's own end-of-enumeration cleanup ever
    /// noticed it. A delivery scheduled for a deferred redelivery still holds its queue's slot for as
    /// long as it is pending, so it still counts toward that queue's occupancy.
    /// </para>
    /// <para>
    /// Elapsing <paramref name="timeout"/> is a normal, non-throwing return — messages still queued at
    /// that point are not delivered (at-most-once), matching this adapter's own <c>closed</c> semantics
    /// elsewhere. Cancelling <paramref name="cancellationToken"/> instead throws
    /// <see cref="OperationCanceledException"/>. Returns an already-completed <see cref="Task"/>, without
    /// allocating a <see cref="CancellationTokenSource"/> or a timer, whenever every active queue is
    /// already drained — including once this adapter has been disposed.
    /// </para>
    /// </remarks>
    /// <exception cref="ArgumentOutOfRangeException">
    /// <paramref name="timeout"/> is negative and not <see cref="Timeout.InfiniteTimeSpan"/>.
    /// </exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled.</exception>
    public Task DrainAsync(TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        if (timeout < TimeSpan.Zero && timeout != Timeout.InfiniteTimeSpan)
        {
            throw new ArgumentOutOfRangeException(
                nameof(timeout), timeout,
                "The drain timeout must not be negative, unless it is Timeout.InfiniteTimeSpan (wait indefinitely).");
        }

        if (Volatile.Read(ref _disposed) != 0)
        {
            return Task.CompletedTask;
        }

        cancellationToken.ThrowIfCancellationRequested();

        SweepReleasedByConsumer();
        return IsDrained() ? Task.CompletedTask : DrainSlowAsync(timeout, cancellationToken);
    }

    /// <summary>
    /// The polling path <see cref="DrainAsync"/> falls back to once the fast, synchronous check finds at
    /// least one active queue not yet drained. Polls every <see cref="DrainPollInterval"/>, sweeping
    /// <see cref="InFlight"/> and re-checking <see cref="IsDrained"/> after each wait, until either every
    /// active queue is drained, <paramref name="timeout"/> elapses, <paramref name="cancellationToken"/>
    /// is cancelled, or this adapter is disposed while the wait is in progress.
    /// </summary>
    private async Task DrainSlowAsync(TimeSpan timeout, CancellationToken cancellationToken)
    {
        TimeSpan clamped = timeout > InMemoryQueue.MaxSupportedWaitTimeout
            ? InMemoryQueue.MaxSupportedWaitTimeout
            : timeout;

        async Task PollUntilDrainedAsync(CancellationToken pollToken)
        {
            while (true)
            {
                if (Volatile.Read(ref _disposed) != 0)
                {
                    return;
                }

                await Task.Delay(DrainPollInterval, _timeProvider, pollToken).ConfigureAwait(false);

                SweepReleasedByConsumer();
                if (IsDrained())
                {
                    return;
                }
            }
        }

        if (clamped == Timeout.InfiniteTimeSpan)
        {
            await PollUntilDrainedAsync(cancellationToken).ConfigureAwait(false);
            return;
        }

        using var timeoutCts = new CancellationTokenSource(clamped, _timeProvider);
        using CancellationTokenSource linked =
            CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutCts.Token);
        try
        {
            await PollUntilDrainedAsync(linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
            when (timeoutCts.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            // The timeout elapsed, not the caller: a normal, non-throwing return (at-most-once) —
            // matching IGracefulDrainTransport's contract. Cancelling cancellationToken itself is not
            // caught here and propagates as OperationCanceledException, as documented on DrainAsync.
        }
    }

    /// <summary>
    /// Claims every entry of <see cref="InFlight"/> whose message was disposed by its consumer without
    /// being settled and releases its queue slot, so such a delivery never strands
    /// <see cref="DrainAsync"/> until its timeout. Two phases, in order: every claimed entry's slot is
    /// released first, and only once every one of them has been released is the per-queue count reported
    /// to <see cref="_diagnostics"/> — so a throwing diagnostics listener can never leave a claimed entry
    /// with its slot still held, which would otherwise leak occupancy that no later drain could ever
    /// observe being freed.
    /// </summary>
    private void SweepReleasedByConsumer()
    {
        List<InFlightDelivery> released = InFlight.TakeReleasedByConsumer();
        if (released.Count == 0)
        {
            return;
        }

        var perQueue = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (InFlightDelivery entry in released)
        {
            entry.Queue.ReleaseSlot();
            perQueue[entry.Queue.Name] = perQueue.GetValueOrDefault(entry.Queue.Name) + 1;
        }

        foreach (KeyValuePair<string, int> dropped in perQueue)
        {
            _diagnostics.DeliveriesDisposedUnsettled(dropped.Key, dropped.Value);
        }
    }

    /// <summary>
    /// Gets whether every queue with an active consumer currently has zero <see cref="InMemoryQueue.Occupancy"/>.
    /// A queue nobody is consuming from (a dead-letter queue included) never affects this result.
    /// </summary>
    private bool IsDrained()
    {
        foreach (InMemoryQueue queue in Broker.Queues)
        {
            if (queue.HasActiveConsumer && queue.Occupancy != 0)
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// Shuts the adapter down: closes every queue — waking any sender still waiting for room with
    /// <c>closed</c> instead of leaving it to wait out its timeout — stops every running consume
    /// enumeration, cancels every pending deferred redelivery (see <see cref="InMemoryDeferScheduler.Dispose"/>),
    /// and drops every delivery still sitting in a queue's channel or still handed to a consumer and
    /// unsettled, releasing its queue slot and returning its buffer to <see cref="BufferPool"/>, with one
    /// aggregated warning log and one metric measurement per affected queue. Idempotent.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Every buffer this adapter is still holding on to at the moment it is disposed — sitting in a
    /// queue's channel, or handed to a consumer and never settled — is returned to <see cref="BufferPool"/>
    /// exactly once before this method returns (or, if a diagnostics listener itself throws, before that
    /// exception propagates): every queue is closed and drained, and every in-flight delivery is released,
    /// entirely before this method reports what was dropped. A <c>Requeue</c> or dead-letter write that
    /// races this call and reaches a queue's channel a moment too late is dropped by that queue on arrival
    /// the same way, and counted toward the same per-queue total — see the similar note on
    /// <see cref="SendBatchAsync"/>.
    /// </para>
    /// <para>
    /// One exception to "every buffer is returned before this method returns": a native-scheduled message
    /// (see <see cref="ScheduleAsync"/>) whose timer had already fired and started re-sending through
    /// <see cref="InMemorySender.SendAsync"/> at the moment this method runs. <see cref="InMemoryMessageScheduler.Dispose"/>
    /// only claims and sweeps entries still sitting in its own pending map — it does not wait for a fire
    /// already in flight to finish. That fire's buffer is still returned to <see cref="BufferPool"/>
    /// exactly once, from its own asynchronous completion (classified as a shutdown drop, not a delivery
    /// failure, once it observes this adapter's shutdown token cancelled), just not necessarily before this
    /// method itself returns — a moment later, on whatever thread that fire's continuation resumes on. This
    /// adapter does not track in-flight fires to wait for them here; documenting the gap is deemed
    /// sufficient given how narrow the window is (the fire's own send call observes the cancelled shutdown
    /// token almost immediately).
    /// </para>
    /// </remarks>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _shutdown.Cancel();

        ImmutableArray<InMemoryQueue> queues = Broker.Queues;

        foreach (InMemoryQueue queue in queues)
        {
            queue.Close(BufferPool);
        }

        foreach (InMemoryQueue queue in queues)
        {
            queue.DropRemaining();
        }

        _deferScheduler?.Dispose();
        _delayedRedeliveryScheduler.Dispose();
        _messageScheduler.Dispose();

        var droppedOnShutdownPerQueue = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (InFlightDelivery entry in InFlight.TakeAll())
        {
            entry.Queue.ReleaseSlot();
            droppedOnShutdownPerQueue[entry.Queue.Name] =
                droppedOnShutdownPerQueue.GetValueOrDefault(entry.Queue.Name) + 1;
        }

        foreach (KeyValuePair<string, int> dropped in droppedOnShutdownPerQueue)
        {
            _diagnostics.DeliveriesDroppedOnShutdown(dropped.Key, dropped.Value);
        }

        foreach (InMemoryQueue queue in queues)
        {
            _diagnostics.DeliveriesDroppedOnDrain(queue.Name, queue.TakeDroppedAfterClose());
        }
    }

    /// <inheritdoc cref="Dispose"/>
    public ValueTask DisposeAsync()
    {
        Dispose();
        return ValueTask.CompletedTask;
    }

    /// <inheritdoc />
    public TimeSpan MaxDelay => InMemoryTransportOptions.MaxDeferDelay;

    /// <inheritdoc />
    /// <remarks>
    /// <para>
    /// Takes the in-flight entry of <paramref name="message"/>, copies its body and schedules the copy back
    /// onto the same queue after <paramref name="delay"/>, with <c>BW-DelayedRedeliveryCount</c> set to
    /// <paramref name="level"/> and <c>BW-DelayedRedeliveryDeferrals</c> counting the repeats at the same
    /// level. The copy reuses the entry's reserved slot, so it never waits for queue capacity, and is a
    /// first delivery again (<c>BW-RedeliveryCount</c> is absent). The original message is only borrowed:
    /// the caller disposes it. <paramref name="delay"/> must lie in <c>[0, MaxDelay]</c>; <see cref="MaxDelay"/>
    /// itself (about 49.7 days) is accepted.
    /// </para>
    /// <para>
    /// <b>Pending limit.</b> At most <see cref="InMemoryTransportOptions.MaxPendingDelayedRedeliveries"/>
    /// redeliveries are pending at once, shared by every endpoint of the adapter. When the limit is
    /// reached the call waits for a free place. That wait honours ONLY <paramref name="cancellationToken"/>:
    /// the caller MUST pass a token that is cancelled when its endpoint stops, because
    /// <see cref="CancellationToken.None"/> can block the stop until some pending timer fires (up to about
    /// 49.7 days). A cancelled wait throws <see cref="OperationCanceledException"/> and leaves the original
    /// in flight, so the caller settles it.
    /// </para>
    /// <para>
    /// <b>Silent exits.</b> The call completes without an effect when the message was already settled or
    /// swept (<see cref="TryTakeInFlight"/> is <see langword="false"/>), and when its body can no longer be
    /// copied because the message was already disposed (the slot is released and the delivery counted as
    /// disposed-unsettled, the same accounting as <c>Defer</c>). Copying may block the calling thread for up
    /// to five seconds while another thread holds a pin on the message, and the call holds its place in the
    /// pending limit meanwhile.
    /// </para>
    /// <para>
    /// <b>Failures.</b> When building the copy fails (including an exception from the buffer-pool observer),
    /// the original is handed to the requeue path — a <c>Warning</c> is logged and the delivery is settled
    /// as <see cref="SettlementAction.Requeue"/>, so it returns to the head of its queue, or goes to the
    /// dead-letter queue when <c>MaxRedeliveries</c> is reached — and the exception propagates. When arming the
    /// timer fails, the scheduler has already released the slot, the buffer and the place, logged an
    /// <c>Error</c> and rethrown: the caller releases nothing and a later settlement of the original is a
    /// no-op. When the adapter is already closed the delivery is dropped as a shutdown drop.
    /// </para>
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="message"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentOutOfRangeException">
    /// <paramref name="level"/> is less than one, or <paramref name="delay"/> is outside <c>[0, MaxDelay]</c>.
    /// </exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled while waiting.</exception>
    public async ValueTask RedeliverAsync(
        InboundMessage message, int level, TimeSpan delay, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(message);
        ArgumentOutOfRangeException.ThrowIfLessThan(level, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(delay, TimeSpan.Zero);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(delay, MaxDelay);

        await _delayedRedeliveryScheduler.WaitForPendingCapacityAsync(cancellationToken).ConfigureAwait(false);

        // The place acquired above belongs to the scheduler once it accepts the entry; every other exit
        // gives it back exactly once.
        bool handedOff = false;
        try
        {
            RedeliverTaken(message, level, delay, ref handedOff);
        }
        finally
        {
            if (!handedOff)
            {
                _delayedRedeliveryScheduler.ReleasePendingCapacity();
            }
        }
    }

    private void RedeliverTaken(InboundMessage message, int level, TimeSpan delay, ref bool handedOff)
    {
        if (!TryTakeInFlight(message, out InFlightDelivery entry))
        {
            return;
        }

        InMemoryQueue queue = entry.Queue;
        byte[]? copy = null;
        RedeliveryPhase phase = RedeliveryPhase.Copy;
        try
        {
            if (!InMemoryBodyCopier.TryCopy(entry, BufferPool, out byte[] rented))
            {
                // The message was disposed before its body could be pinned: same accounting as Defer.
                queue.ReleaseSlot();
                _diagnostics.DeliveriesDisposedUnsettled(queue.Name, 1);
                return;
            }

            copy = rented;
            phase = RedeliveryPhase.Build;

            InMemoryHeaderSet previous = entry.Delivery.Headers;
            int currentLevel = DelayedRedeliveryHeaderValues.ReadOrZero(previous, DelayedRedeliveryHeaders.Count);
            int deferrals = level == currentLevel
                ? SaturatingIncrement(DelayedRedeliveryHeaderValues.ReadOrZero(previous, DelayedRedeliveryHeaders.Deferrals))
                : 0;
            InMemoryHeaderSet headers = DelayedRedeliveryHeadersFactory(previous, level, deferrals);
            var redelivery = new InMemoryDelivery(copy, entry.Delivery.Length, headers, redeliveryCount: 0);

            phase = RedeliveryPhase.Schedule;
            if (_delayedRedeliveryScheduler.TrySchedule(queue, redelivery, delay))
            {
                handedOff = true; // the slot, the buffer and the place now belong to the scheduler
                return;
            }

            // The scheduler was already closed before it accepted anything: a shutdown drop.
            phase = RedeliveryPhase.Dropped;
            queue.ReleaseSlot();
            BufferPool.Return(copy);
            _diagnostics.DeliveriesDroppedOnShutdown(queue.Name, 1);
        }
        catch (Exception exception) when (phase is RedeliveryPhase.Copy or RedeliveryPhase.Build)
        {
            // This adapter still owns the taken entry and its slot: hand it to the requeue path (head of the
            // queue, or the dead-letter queue at MaxRedeliveries) instead of losing it, then rethrow.
            if (copy is not null)
            {
                BufferPool.Return(copy);
            }

            _diagnostics.DelayedRedeliveryReturnedToQueue(queue.Name, exception);
            _settlement.Settle(SettlementAction.Requeue, entry);
            throw;
        }
        catch (Exception) when (phase == RedeliveryPhase.Schedule)
        {
            // Every exception from TrySchedule means "accepted and rolled back" (slot, buffer and place
            // already released by the scheduler): nothing is cleaned up here, or the slot and the buffer
            // would be released twice.
            handedOff = true;
            throw;
        }
    }

    private static int SaturatingIncrement(int value) => value == int.MaxValue ? value : value + 1;

    private enum RedeliveryPhase
    {
        Copy,
        Build,
        Schedule,
        Dropped,
    }

    /// <inheritdoc />
    /// <remarks>
    /// <para>
    /// Mirrors RabbitMQ's settlement map: <see cref="SettlementAction.Ack"/> only releases the source
    /// queue's slot (the message's own <see cref="InboundMessage.Dispose"/> returns its buffer);
    /// <see cref="SettlementAction.Nack"/> and <see cref="SettlementAction.Reject"/> dead-letter (a
    /// declared <c>x-dead-letter-exchange</c> on the source queue, or the delivery is dropped with a
    /// <see cref="LogLevel.Warning"/> log and a counter); <see cref="SettlementAction.Requeue"/> puts a
    /// copy back at the head of the source queue with an incremented redelivery count, unless
    /// <see cref="InMemoryTransportOptions.MaxRedeliveries"/> is already reached, in which case it
    /// dead-letters instead. <see cref="SettlementAction.Defer"/> throws <see cref="NotSupportedException"/>
    /// when <see cref="InMemoryTransportOptions.DeferEnabled"/> is off; when it is on, a copy is scheduled
    /// for write-back to the same, already-reserved slot after <see cref="InMemoryTransportOptions.DeferDelay"/>
    /// — never checked against <see cref="InMemoryTransportOptions.MaxRedeliveries"/>. Configuring
    /// <c>EnableDefer()</c> together with a receive endpoint that declares per-key ordering is rejected at
    /// startup, since a deferred redelivery would otherwise reorder that endpoint's stream.
    /// </para>
    /// <para>
    /// This method is never <see langword="async"/> and never waits for anything — it always returns an
    /// already-completed <see cref="Task"/>, and <paramref name="cancellationToken"/> is never checked.
    /// Argument and action validation happens before the delivery is claimed from <see cref="InFlight"/>;
    /// see <see cref="TryTakeInFlight"/>.
    /// </para>
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="message"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="action"/> is not a known <see cref="SettlementAction"/>.</exception>
    /// <exception cref="NotSupportedException">
    /// <paramref name="action"/> is <see cref="SettlementAction.Defer"/> and
    /// <see cref="InMemoryTransportOptions.DeferEnabled"/> is off.
    /// </exception>
    public Task SettleAsync(
        SettlementAction action,
        InboundMessage message,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(message);

        switch (action)
        {
            case SettlementAction.Ack:
            case SettlementAction.Nack:
            case SettlementAction.Reject:
            case SettlementAction.Requeue:
                break;

            case SettlementAction.Defer when !Options.DeferEnabled:
                throw new NotSupportedException(
                    "The in-memory transport operation 'Defer' requires EnableDefer() on the in-memory " +
                    "configurator. The delivery was left in flight and can still be settled with another action.");

            case SettlementAction.Defer:
                // DeferEnabled is on: falls through to the common claim-and-settle path below, exactly
                // like Ack/Nack/Reject/Requeue. _settlement.Settle routes it to _deferScheduler, which is
                // guaranteed non-null whenever DeferEnabled is on (see the constructor).
                break;

            default:
                throw new ArgumentOutOfRangeException(nameof(action), action, "Unknown settlement action.");
        }

        if (!TryTakeInFlight(message, out InFlightDelivery entry))
        {
            return Task.CompletedTask;
        }

        _settlement.Settle(action, entry);
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    /// <remarks>
    /// The in-memory topology is sealed at construction and cannot change afterwards. A declaration
    /// that is reference-equal to <see cref="InMemoryTransportOptions.Topology"/> (the instance the
    /// registry was built from) or structurally equivalent to it is an idempotent no-op. Any other
    /// declaration is rejected: an unsupported exchange type throws
    /// <see cref="BareWireTransportException"/>; any other difference — including a queue argument the
    /// in-memory transport does not support, such as adding a TTL to a queue that had none at build
    /// time — throws <see cref="BareWireConfigurationException"/>, because the frozen-topology check
    /// always takes precedence over the unsupported-argument check on this path.
    /// </remarks>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="topology"/> is <see langword="null"/>.</exception>
    /// <exception cref="BareWireTransportException">
    /// Thrown when <paramref name="topology"/> declares an exchange with
    /// <see cref="ExchangeType.Headers"/> or <see cref="ExchangeType.ConsistentHash"/>.
    /// </exception>
    /// <exception cref="BareWireConfigurationException">
    /// Thrown when <paramref name="topology"/> is not identical to the topology sealed when this
    /// transport was built.
    /// </exception>
    public Task DeployTopologyAsync(
        TopologyDeclaration topology,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(topology);
        cancellationToken.ThrowIfCancellationRequested();

        if (ReferenceEquals(topology, Options.Topology))
        {
            return Task.CompletedTask;
        }

        InMemoryTopologyInterpreter.ThrowIfUnsupportedExchangeTypes(topology);

        NormalizedTopology normalized = InMemoryTopologyInterpreter.Normalize(topology);
        if (!normalized.IsEquivalentTo(Registry.Declared))
        {
            throw new BareWireConfigurationException(
                optionName: "DeployTopologyAsync",
                optionValue:
                    $"{normalized.Exchanges.Count} exchanges, {normalized.Queues.Count} queues, " +
                    $"{normalized.ExchangeQueueBindings.Count + normalized.ExchangeExchangeBindings.Count} bindings",
                expectedValue:
                    "a declaration identical to the topology sealed when the transport was built " +
                    "(the in-memory topology cannot change at runtime)");
        }

        return Task.CompletedTask;
    }

    /// <inheritdoc />
    /// <remarks>
    /// <para>
    /// "Native" here means this adapter's own <see cref="InMemoryMessageScheduler"/>, not a broker-side
    /// feature — the in-memory transport has no broker. The destination is resolved once, at schedule
    /// time, against the sealed topology this adapter was built with (the <c>BW-Exchange</c> header, or
    /// <see cref="ExchangeRegistry.DefaultExchangeName"/> when absent): an unresolvable destination throws
    /// <see cref="BareWireTransportException"/> here rather than deploying topology at runtime, and a
    /// delay beyond the <see cref="ITimer"/> due-time limit (about 49.7 days) throws
    /// <see cref="ArgumentOutOfRangeException"/> — both before this call takes ownership of anything.
    /// </para>
    /// <para>
    /// No queue slot is reserved while the message is pending: once its due time is reached, the copy
    /// goes through the ordinary <see cref="SendBatchAsync"/> path and is subject to the same queue
    /// capacity, <see cref="InMemoryTransportOptions.SendTimeout"/>, and rejection behavior as any other
    /// send, with no retry on a rejection. The number of pending scheduled messages is bounded
    /// independently of any queue's own capacity; see the package README's "Scheduled delivery" section.
    /// A message still pending when this adapter is disposed is dropped, never delivered — in-memory
    /// scheduled delivery has no persistence across a process restart, the same as every other delivery
    /// on this transport.
    /// </para>
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="message"/> is <see langword="null"/>.</exception>
    /// <exception cref="ObjectDisposedException">The adapter has been disposed.</exception>
    /// <exception cref="ArgumentOutOfRangeException">
    /// The delay until <paramref name="scheduledEnqueueTime"/> exceeds the in-memory timer's due-time limit.
    /// </exception>
    /// <exception cref="BareWireTransportException">
    /// The destination does not resolve to any queue in the sealed topology, the body exceeds
    /// <see cref="InMemoryTransportOptions.MaxMessageSize"/>, or the pending-message cap is reached.
    /// </exception>
    public Task<ScheduledMessageToken> ScheduleAsync(
        OutboundMessage message,
        DateTimeOffset scheduledEnqueueTime,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(message);
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

        return Task.FromResult(_messageScheduler.Schedule(message, scheduledEnqueueTime, cancellationToken));
    }

    /// <inheritdoc />
    /// <remarks>
    /// Best-effort and idempotent: a <paramref name="token"/> naming an unknown id, an id whose message
    /// already fired, or an id whose stored destination does not match <paramref name="token"/>'s own is
    /// silently a no-op — never an exception. Cancelling a token issued by another adapter instance (or a
    /// forged one) is safe for the same reason; see <see cref="INativeMessageScheduler"/>'s remarks on
    /// <see cref="ScheduledMessageToken.Destination"/> not being a security token.
    /// </remarks>
    public Task CancelScheduledAsync(ScheduledMessageToken token, CancellationToken cancellationToken = default)
    {
        _messageScheduler.Cancel(token);
        return Task.CompletedTask;
    }
}
