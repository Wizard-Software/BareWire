using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using BareWire.Abstractions;
using BareWire.Abstractions.Configuration;
using BareWire.Abstractions.Exceptions;
using BareWire.Abstractions.Pipeline;
using BareWire.Abstractions.Saga;
using BareWire.Abstractions.Serialization;
using BareWire.Abstractions.Topology;
using BareWire.Abstractions.Transport;
using BareWire.Configuration;
using BareWire.DelayedRedelivery;
using BareWire.FlowControl;
using BareWire.Pipeline.Retry;
using BareWire.Serialization;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace BareWire.Bus;

internal sealed partial class BareWireBusControl : IBusControl
{
    private readonly BareWireBus _bus;
    private readonly ITransportAdapter? _adapter;
    private readonly FlowController _flowController;
    private readonly BusConfigurator _configurator;
    private readonly ILogger<BareWireBusControl> _logger;
    private readonly TopologyDeclaration? _topology;
    private readonly IReadOnlyList<EndpointBinding> _endpointBindings;
    private readonly IDeserializerResolver _deserializerResolver;
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly Abstractions.Observability.IBareWireInstrumentation _instrumentation;
    private readonly ILoggerFactory _loggerFactory;
    private readonly IReadOnlyList<ISagaMessageDispatcher> _sagaDispatchers;
    private readonly TimeSpan _drainTimeout;
    private readonly TimeSpan _interruptedHandlerGrace;
    private readonly IReadOnlyList<IDelayedRedeliveryIntervalConstraint> _delayedRedeliveryConstraints;
    private readonly IReadOnlyList<IMessageMiddleware> _configuredMiddleware;

    private readonly object _stateLock = new();
    private readonly List<Task> _consumeTasks = [];
    private readonly List<Task> _consumersSubscribed = [];
    private CancellationTokenSource? _consumeCts;
    private bool _started;

    // How often the graceful-drain quiescence check re-observes the publish loop and the
    // transport's own accepted-message counters while waiting for them to settle. Applies only
    // during shutdown, bounded by _drainTimeout — never on any hot path.
    private static readonly TimeSpan QuiescencePollInterval = TimeSpan.FromMilliseconds(5);

    internal BareWireBusControl(
        BareWireBus bus,
        ITransportAdapter? adapter,
        FlowController flowController,
        BusConfigurator configurator,
        ILogger<BareWireBusControl> logger,
        TopologyDeclaration? topology,
        IReadOnlyList<EndpointBinding> endpointBindings,
        IDeserializerResolver deserializerResolver,
        IServiceScopeFactory scopeFactory,
        Abstractions.Observability.IBareWireInstrumentation instrumentation,
        ILoggerFactory loggerFactory,
        IReadOnlyList<ISagaMessageDispatcher> sagaDispatchers,
        BusShutdownOptions? shutdownOptions = null,
        IReadOnlyList<IDelayedRedeliveryIntervalConstraint>? delayedRedeliveryConstraints = null,
        IReadOnlyList<IMessageMiddleware>? configuredMiddleware = null)
    {
        _configuredMiddleware = configuredMiddleware ?? [];
        _bus = bus ?? throw new ArgumentNullException(nameof(bus));

        // The adapter is intentionally nullable (15.3 / C1): a missing transport must produce the
        // friendly BareWireConfigurationException from StartAsync, not a raw ArgumentNullException
        // (or InvalidOperationException from GetRequiredService) during DI graph construction.
        _adapter = adapter;
        _flowController = flowController ?? throw new ArgumentNullException(nameof(flowController));
        _configurator = configurator ?? throw new ArgumentNullException(nameof(configurator));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _topology = topology;
        _endpointBindings = endpointBindings ?? [];
        _deserializerResolver = deserializerResolver ?? throw new ArgumentNullException(nameof(deserializerResolver));
        _scopeFactory = scopeFactory ?? throw new ArgumentNullException(nameof(scopeFactory));
        _instrumentation = instrumentation ?? throw new ArgumentNullException(nameof(instrumentation));
        _loggerFactory = loggerFactory ?? throw new ArgumentNullException(nameof(loggerFactory));
        _sagaDispatchers = sagaDispatchers ?? [];
        shutdownOptions ??= new BusShutdownOptions();
        _drainTimeout = shutdownOptions.DrainTimeout;
        _interruptedHandlerGrace = shutdownOptions.InterruptedHandlerGrace;

        // The null -> [] default exists for tests that construct the control directly. The DI factory always
        // passes the registered constraints, so a production bus never runs with the constraints silently dropped.
        _delayedRedeliveryConstraints = delayedRedeliveryConstraints ?? [];
    }

    // ── IBusControl ───────────────────────────────────────────────────────────

    public async Task<BusHandle> StartAsync(CancellationToken cancellationToken = default)
    {
        // Fail fast: validate configuration before attempting to start the bus.
        // Transport presence is determined by the FACT that an ITransportAdapter was resolved into
        // this control (D5 / ADR-028). Since 15.3 the adapter is resolved via GetService (nullable),
        // so a missing transport leaves _adapter null and the validator raises the friendly
        // BareWireConfigurationException FIRST — before any raw DI/NRE error can leak out (C1 / E6).
        bool transportRegistered = _adapter is not null;
        ConfigurationValidator.Validate(_configurator, transportRegistered);

        // Retry policies are materialized when the receive endpoints are constructed (after the bus is
        // marked started), so an empty or out-of-range retry configuration is validated here, before _started = true.
        ValidateRetryPolicies();

        // Delayed redelivery is validated here, after the retry validation and before the bus is marked started,
        // so a rejected configuration has no side effects. Startup only. The validated policies are indexed like
        // _endpointBindings and are the instances the endpoint stage must receive (never materialized again).
        // Each runner below receives the policy of its own binding (same index), so the endpoint stage works with the
        // validated instance and the configuration is never materialized a second time.
        DelayedRedeliveryPolicy?[] delayedRedeliveryPolicies = DelayedRedeliveryStartupValidator.Validate(
            _endpointBindings, _adapter!, _delayedRedeliveryConstraints, _logger);

        // Advisory diagnostic (SEC-13 / ADR-030 §Security): an endpoint that declares AcceptUntyped()
        // without a registered schema-validation middleware exposes a type-less foreign-input trust
        // boundary. Emit a warning naming the endpoint (no raw routing key — none exists at startup).
        // The bus only goes live here in StartAsync, so this is the right gate; DeployTopologyAsync
        // starts no consumers and is intentionally not covered.
        // Task 19.11: read from the MATERIALIZED _endpointBindings/_topology (definition-merged
        // ConsumerDefinition<T> flags are invisible to _configurator.ReceiveEndpoints).
        UntypedTrustBoundaryDiagnostic.Run(_endpointBindings, _topology, _configurator, _logger);

        // After validation succeeds, the adapter is guaranteed non-null (the validator throws
        // otherwise). Capture it in a non-null local so the remainder of StartAsync stays
        // warning-free under TreatWarningsAsErrors (R4).
        ITransportAdapter adapter = _adapter!;

        lock (_stateLock)
        {
            if (_started)
                throw new InvalidOperationException("Bus is already started. Call StopAsync before starting again.");

            _started = true;
        }

        LogBusStarting(_logger, _bus.BusId);

        // A transport that prepares broker resources while the bus starts (for example its connections) does it
        // here, before topology deployment and before any loop runs.
        if (adapter is ITransportStartHook startHook)
        {
            try
            {
                // Built inside the try block: a configuration error found here must leave the bus not started too.
                TransportStartContext startContext = CreateTransportStartContext(delayedRedeliveryPolicies);
                await startHook.OnBusStartingAsync(startContext, cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                // A failed start must leave the bus not started, so a later StartAsync can run again.
                lock (_stateLock)
                {
                    _started = false;
                }

                throw;
            }
        }

        // Deploy topology (exchanges, queues, bindings) to the broker.
        if (_topology is not null)
        {
            await adapter.DeployTopologyAsync(_topology, cancellationToken).ConfigureAwait(false);
            LogTopologyDeployed(_logger, _topology.Exchanges.Count, _topology.Queues.Count);
        }

        // Start the publish loop.
        _bus.StartPublishing();

        // Start a consume loop for each configured receive endpoint.
        _consumeCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        CancellationToken consumeToken = _consumeCts.Token;

        // Saga dispatchers are injected via constructor — shared across all endpoints.
        // Each endpoint's ReceiveEndpointRunner filters to only the dispatchers relevant to it.
        // Indexed loop: the validated policies are indexed like _endpointBindings, and a binding without any
        // consumer is skipped below, so a separate counter would drift from the binding index.
        for (int index = 0; index < _endpointBindings.Count; index++)
        {
            EndpointBinding binding = _endpointBindings[index];
            if (binding.Consumers.Count == 0
                && binding.RawConsumers.Count == 0
                && binding.SagaTypes.Count == 0)
                continue;

            // Resolve per-endpoint deserializer override if configured (task 11.8).
            IDeserializerResolver endpointResolver = _deserializerResolver;
            if (binding.DeserializerOverrideType is not null)
            {
                await using AsyncServiceScope scope = _scopeFactory.CreateAsyncScope();
                IMessageDeserializer perEndpointDeserializer =
                    (IMessageDeserializer)scope.ServiceProvider.GetRequiredService(binding.DeserializerOverrideType);
                endpointResolver = new SingleDeserializerResolver(perEndpointDeserializer);
            }

            // Per-consumer MassTransit envelope opt-in (task 18.5, D4 precedence): if any consumer
            // on this endpoint opts into MT envelope deserialization, resolve the MT deserializer
            // from the GLOBAL chain (not from endpointResolver — per-consumer must shadow per-endpoint).
            // Fail-fast when AddMassTransitEnvelopeDeserializer() has not been called so the bus never
            // starts accepting messages with a misconfigured deserializer chain (fail-closed / SEC).
            IMessageDeserializer? mtDeserializer = null;
            if (binding.Consumers.Any(c => c.UseMassTransitEnvelope))
            {
                IMessageDeserializer mt = _deserializerResolver.Resolve("application/vnd.masstransit+json");
                if (mt.ContentType != "application/vnd.masstransit+json")
                {
                    throw new BareWireConfigurationException(
                        optionName: $"UseMassTransitEnvelope (endpoint '{binding.EndpointName}')",
                        optionValue: mt.ContentType,
                        expectedValue: "Call services.AddMassTransitEnvelopeDeserializer() before starting the bus.");
                }

                mtDeserializer = mt;
            }

            // Validate consumer ordering configuration at startup (fail-fast, R8.11).
            // Throws BareWireConfigurationException when no guaranteed ordering path is declared.
            // Resolver is validate-only — the returned struct is discarded (OQ2: runner reads
            // binding.Ordering directly; ResolvedConsumerOrdering is not threaded into the runner).
            if (binding.Ordering is not null)
            {
                ConsumerOrderingStrategyResolver.Resolve(
                    binding.Ordering,
                    adapter.Capabilities,
                    adapter.TransportName,
                    binding.EndpointName);
            }

            var runner = new ReceiveEndpointRunner(
                binding,
                adapter,
                endpointResolver,
                _bus, // IPublishEndpoint
                _bus, // ISendEndpointProvider
                _scopeFactory,
                _flowController,
                _instrumentation,
                _loggerFactory.CreateLogger<ReceiveEndpointRunner>(),
                _sagaDispatchers,
                _loggerFactory,
                mtDeserializer,
                delayedRedeliveryPolicy: delayedRedeliveryPolicies[index],
                configuredMiddleware: _configuredMiddleware,
                isBusClosed: () => _bus.IsClosed);

            TaskCompletionSource subscribed = new(TaskCreationOptions.RunContinuationsAsynchronously);
            Task consumer = Task.Run(
                () =>
                {
                    // The loop reaches the transport before it first yields, so the endpoint has its consumer once
                    // the call returns.
                    Task loop = runner.RunAsync(consumeToken);
                    subscribed.TrySetResult();
                    return loop;
                },
                CancellationToken.None);
            lock (_stateLock)
            {
                _consumersSubscribed.Add(subscribed.Task);
                _consumeTasks.Add(consumer);
            }
        }

        LogBusStarted(_logger, _bus.BusId);

        return await Task.FromResult(new BusHandle(_bus.BusId)).ConfigureAwait(false);
    }

    public async Task StopAsync(CancellationToken cancellationToken = default)
    {
        lock (_stateLock)
        {
            if (!_started)
                return;

            _started = false;
        }

        LogBusStopping(_logger, _bus.BusId);

        // When the transport adapter buffers accepted messages in process (for example the
        // in-memory transport), cancelling consumer loops immediately would silently drop those
        // messages. Let consumers and the publish loop keep running until a stable quiescence
        // check passes, the drain time limit elapses, or the caller's own cancellation token is
        // cancelled — whichever happens first. Adapters that do not implement this coordination
        // protocol (broker-backed transports) are unaffected: the shutdown path below then runs
        // exactly as it did before this drain step existed.
        if (_adapter is IGracefulDrainTransport drainTransport && _consumeCts is not null)
        {
            await DrainBeforeCancellingConsumersAsync(drainTransport, cancellationToken).ConfigureAwait(false);
        }

        // Cancel consume loops.
        (CancellationTokenSource? consumeCts, Task[] consumeTasks) = TakeConsumers();
        if (consumeCts is not null)
        {
            await CancelConsumersAsync(consumeCts).ConfigureAwait(false);

            // A handler that ignores its token may be blocked in a publish that only closing the bus can end, so the
            // wait needs a limit: the caller's token, or DrainTimeout when that token cannot be cancelled.
            Task consumersEnded = WaitForConsumersAsync(consumeTasks);
            TimeSpan handlerLimit = cancellationToken.CanBeCanceled ? Timeout.InfiniteTimeSpan : _drainTimeout;
            bool ended = await EndsWithinAsync(consumersEnded, handlerLimit, cancellationToken).ConfigureAwait(false);

            if (!ended)
            {
                LogHandlersInterrupted(_logger, _bus.BusId);
                await CloseUnderConsumersAsync(consumeCts, consumersEnded).ConfigureAwait(false);
            }
            else
            {
                consumeCts.Dispose();
            }
        }

        await _bus.DisposeAsync().ConfigureAwait(false);

        LogBusStopped(_logger, _bus.BusId);
    }

    // Only the first caller, StopAsync or DisposeAsync, gets the consumers and has to stop them.
    private (CancellationTokenSource? ConsumeCts, Task[] ConsumeTasks) TakeConsumers()
    {
        lock (_stateLock)
        {
            CancellationTokenSource? consumeCts = _consumeCts;
            Task[] consumeTasks = [.. _consumeTasks];
            _consumeCts = null;
            _consumeTasks.Clear();
            _consumersSubscribed.Clear();
            return (consumeCts, consumeTasks);
        }
    }

    // Closes the bus while cancelled consumers still run. Their blocked publishes fail, and they get a short time to
    // end and to give their messages back.
    private async Task CloseUnderConsumersAsync(CancellationTokenSource consumeCts, Task consumersEnded)
    {
        await _bus.DisposeAsync().ConfigureAwait(false);

        // A handler that still runs keeps using the token, so its source is then left to the garbage collector.
        if (await EndsWithinAsync(consumersEnded, _interruptedHandlerGrace, CancellationToken.None)
            .ConfigureAwait(false))
        {
            consumeCts.Dispose();
        }
        else
        {
            LogHandlersAbandoned(_logger, _bus.BusId, _interruptedHandlerGrace.TotalMilliseconds);
        }
    }

    // Never throws: a callback that a handler registered on its token must not keep the bus open.
    private async Task CancelConsumersAsync(CancellationTokenSource consumeCts)
    {
        try
        {
            await consumeCts.CancelAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            LogConsumeShutdownError(_logger, ex);
        }
    }

    // Completes once every consumer loop has ended. Never throws, so it may be left behind unobserved.
    private async Task WaitForConsumersAsync(Task[] consumeTasks)
    {
        try
        {
            await Task.WhenAll(consumeTasks).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Expected during graceful shutdown.
        }
        catch (Exception ex)
        {
            LogConsumeShutdownError(_logger, ex);
        }
    }

    private static async Task<bool> EndsWithinAsync(Task task, TimeSpan limit, CancellationToken cancellationToken)
    {
        try
        {
            await task.WaitAsync(limit, cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (Exception ex) when (ex is TimeoutException or OperationCanceledException)
        {
            return task.IsCompleted;
        }
    }

    /// <summary>
    /// Waits for a stable quiescence signal — the transport's accepted-message counters and the
    /// publish loop both idle, checked twice in the same pass with no batch passing through in
    /// between — before <see cref="StopAsync"/> cancels consumer loops, so in-flight work
    /// (including a follow-up message published from a handler right before it acknowledges its
    /// own message) has a chance to be accepted by the transport first. Bounded by
    /// <see cref="_drainTimeout"/> or by <paramref name="cancellationToken"/>, whichever elapses
    /// first. Any failure while draining is logged and swallowed — shutdown always proceeds to
    /// cancelling consumer loops, it must never be blocked by a transport error.
    /// </summary>
    private async Task DrainBeforeCancellingConsumersAsync(
        IGracefulDrainTransport drainTransport, CancellationToken cancellationToken)
    {
        long startTimestamp = Stopwatch.GetTimestamp();
        LogDrainStarting(_logger, _bus.BusId, _drainTimeout.TotalMilliseconds);

        CancellationTokenSource? budgetCts = null;
        try
        {
            // The transport's own "timeout" argument is only a hint an adapter may or may not
            // honour — this token is what actually enforces the limit, whether it is reached
            // because DrainTimeout elapsed or because the caller cancelled cancellationToken.
            // Every DrainAsync call is additionally awaited through WaitAsync(budget), so an
            // adapter that ignores both its timeout and its token cannot stall shutdown.
            budgetCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            budgetCts.CancelAfter(_drainTimeout);

            // A transport drains only the queues that have a consumer. Right after the start a consumer may not be
            // there yet, and the messages of its queue would be dropped.
            Task[] consumersSubscribed;
            lock (_stateLock)
                consumersSubscribed = [.. _consumersSubscribed];
            await Task.WhenAll(consumersSubscribed).WaitAsync(budgetCts.Token).ConfigureAwait(false);

            while (true)
            {
                // (1) Wait for the transport's own accepted-message counters to reach zero.
                await drainTransport.DrainAsync(RemainingBudget(), budgetCts.Token)
                    .WaitAsync(budgetCts.Token).ConfigureAwait(false);
                await ThrowIfBudgetExhaustedAsync(budgetCts).ConfigureAwait(false);

                // (2) Snapshot the publish loop's idleness and batch epoch.
                long epochBeforeRecheck = _bus.PublishBatchEpoch;
                bool idle = _bus.IsPublishIdle;

                if (idle)
                {
                    // (3) Re-check the transport's counters — a message accepted between (1) and
                    // (2) must be drained again before quiescence can be declared.
                    await drainTransport.DrainAsync(RemainingBudget(), budgetCts.Token)
                        .WaitAsync(budgetCts.Token).ConfigureAwait(false);
                    await ThrowIfBudgetExhaustedAsync(budgetCts).ConfigureAwait(false);

                    // (4) Quiescence requires the publish loop to still be idle with no batch
                    // having passed through it since (2) — closing the window where a follow-up
                    // message could have been published and already sent between the two checks.
                    if (_bus.IsPublishIdle && _bus.PublishBatchEpoch == epochBeforeRecheck)
                        break;
                }

                await Task.Delay(QuiescencePollInterval, budgetCts.Token).ConfigureAwait(false);
            }

            double completedElapsedMs = Stopwatch.GetElapsedTime(startTimestamp).TotalMilliseconds;
            LogDrainCompleted(_logger, _bus.BusId, completedElapsedMs);
        }
        catch (OperationCanceledException) when (budgetCts is not null && budgetCts.IsCancellationRequested)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                double cancelledElapsedMs = Stopwatch.GetElapsedTime(startTimestamp).TotalMilliseconds;
                LogDrainCancelled(_logger, _bus.BusId, cancelledElapsedMs);
            }
            else
            {
                LogDrainTimedOut(_logger, _bus.BusId, _drainTimeout.TotalMilliseconds);
            }
        }
        catch (Exception ex)
        {
            LogDrainError(_logger, _bus.BusId, ex);
        }
        finally
        {
            budgetCts?.Dispose();
        }

        TimeSpan RemainingBudget()
        {
            TimeSpan elapsed = Stopwatch.GetElapsedTime(startTimestamp);
            TimeSpan remaining = _drainTimeout - elapsed;
            return remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero;
        }

        // A DrainAsync call that returned because its own timeout elapsed says nothing about the
        // transport's counters, so an exhausted budget is treated as a timeout, never as quiescence.
        async Task ThrowIfBudgetExhaustedAsync(CancellationTokenSource budget)
        {
            if (RemainingBudget() == TimeSpan.Zero)
                await budget.CancelAsync().ConfigureAwait(false);

            budget.Token.ThrowIfCancellationRequested();
        }
    }

    // The policies are indexed like _endpointBindings. A binding without consumers is skipped by the endpoint
    // start loop, so its delayed redelivery never runs and does not make the start fail fast.
    private TransportStartContext CreateTransportStartContext(DelayedRedeliveryPolicy?[] policies)
    {
        List<string>? endpoints = null;
        Dictionary<string, IReadOnlyList<TimeSpan>>? schedules = null;
        for (int index = 0; index < _endpointBindings.Count; index++)
        {
            EndpointBinding binding = _endpointBindings[index];
            if (policies[index] is null
                || (binding.Consumers.Count == 0 && binding.RawConsumers.Count == 0 && binding.SagaTypes.Count == 0))
                continue;

            IReadOnlyList<TimeSpan> intervals = policies[index]!.Intervals;
            schedules ??= new Dictionary<string, IReadOnlyList<TimeSpan>>(StringComparer.Ordinal);

            // One schedule per endpoint name: the transport matches it with the one declaration of that queue, so two
            // bindings of the same name with different intervals cannot both be validated.
            if (!schedules.TryAdd(binding.EndpointName, intervals)
                && !schedules[binding.EndpointName].SequenceEqual(intervals))
            {
                throw new BareWireConfigurationException(
                    optionName: $"{binding.EndpointName}.DelayedRedelivery.Intervals",
                    optionValue: null,
                    expectedValue: "one delayed-redelivery schedule per receive endpoint name");
            }

            (endpoints ??= []).Add(binding.EndpointName);
        }

        // A context from the bus always carries a non-null schedule map: that is the signal the transport uses to
        // validate the topology, so the empty case must not be null.
        IReadOnlyDictionary<string, IReadOnlyList<TimeSpan>> scheduleView = schedules is null
            ? ReadOnlyDictionary<string, IReadOnlyList<TimeSpan>>.Empty
            : schedules;

        return new TransportStartContext(endpoints ?? [], _topology, scheduleView);
    }

    /// <summary>
    /// Validates every endpoint-level and consumer-level retry configuration. Runs before the bus is marked
    /// started, so an invalid policy aborts the start instead of failing later while a message is delivered.
    /// </summary>
    internal void ValidateRetryPolicies()
    {
        const string ConsumerRetryExpected = "retryCount 0..100; each delay 00:00:00..01:00:00";

        foreach (EndpointBinding binding in _endpointBindings)
        {
            if (binding.RetryCount is < 0 or > RetryPolicyLimits.MaxRetryCount)
            {
                throw new BareWireConfigurationException(
                    optionName: $"{binding.EndpointName}.RetryCount",
                    optionValue: binding.RetryCount.ToString(CultureInfo.InvariantCulture),
                    expectedValue: $"0..{RetryPolicyLimits.MaxRetryCount.ToString(CultureInfo.InvariantCulture)}");
            }

            // The interval is only used when retries are enabled.
            if (binding.RetryCount > 0
                && (binding.RetryInterval < TimeSpan.Zero || binding.RetryInterval > RetryPolicyLimits.MaxDelay))
            {
                throw new BareWireConfigurationException(
                    optionName: $"{binding.EndpointName}.RetryInterval",
                    optionValue: binding.RetryInterval.ToString("c", CultureInfo.InvariantCulture),
                    expectedValue: $"00:00:00..{RetryPolicyLimits.MaxDelay.ToString("c", CultureInfo.InvariantCulture)}");
            }

            foreach (ConsumerRegistration consumer in binding.Consumers)
            {
                if (consumer.ConfigureRetry is null)
                {
                    continue;
                }

                string optionName = $"{binding.EndpointName}:{consumer.ConsumerType.Name}.Retry";

                try
                {
                    _ = RetryPolicyMaterializer.Materialize(consumer.ConfigureRetry);
                }
                catch (InvalidOperationException ex)
                {
                    throw new BareWireConfigurationException(
                        optionName: optionName,
                        expectedValue: "a retry strategy (Interval/Incremental/Exponential)",
                        innerException: ex);
                }
                catch (ArgumentOutOfRangeException ex)
                {
                    throw new BareWireConfigurationException(
                        optionName: optionName,
                        expectedValue: ConsumerRetryExpected,
                        innerException: ex);
                }
            }
        }
    }

    public async Task DeployTopologyAsync(CancellationToken cancellationToken = default)
    {
        // Validate transport presence (the adapter is nullable since 15.3 / C1) so a missing
        // transport surfaces the friendly BareWireConfigurationException rather than a raw NRE,
        // even when topology is deployed independently of StartAsync.
        ConfigurationValidator.Validate(_configurator, transportRegistered: _adapter is not null);
        ITransportAdapter adapter = _adapter!;

        TopologyDeclaration topology = _topology ?? new TopologyDeclaration();
        await adapter.DeployTopologyAsync(topology, cancellationToken).ConfigureAwait(false);
    }

    public BusHealthStatus CheckHealth()
    {
        IReadOnlyCollection<string> endpointNames = _flowController.GetAllEndpointNames();

        BusHealthStatus? transportHealth = _adapter is ITransportHealthSource healthSource
            ? healthSource.GetHealth()
            : null;

        List<EndpointHealthStatus> endpointStatuses = new(endpointNames.Count + (transportHealth?.Endpoints.Count ?? 0));
        BusStatus flowControlWorstStatus = BusStatus.Healthy;

        foreach (string endpointName in endpointNames)
        {
            BusStatus status = _flowController.CheckHealth(endpointName);

            if (status > flowControlWorstStatus)
                flowControlWorstStatus = status;

            endpointStatuses.Add(new EndpointHealthStatus(endpointName, status, Description: null));
        }

        BusStatus worstStatus = flowControlWorstStatus;

        // Worst status contributed by the transport itself (aggregate and per-queue), tracked separately
        // so that its description is only appended when the transport is the one reporting trouble.
        BusStatus transportWorstStatus = BusStatus.Healthy;

        if (transportHealth is not null)
        {
            endpointStatuses.AddRange(transportHealth.Endpoints);

            transportWorstStatus = transportHealth.Status;

            foreach (EndpointHealthStatus endpoint in transportHealth.Endpoints)
            {
                if (endpoint.Status > transportWorstStatus)
                    transportWorstStatus = endpoint.Status;
            }

            if (transportWorstStatus > worstStatus)
                worstStatus = transportWorstStatus;
        }

        // The capacity wording is used only when flow control contributes the worst status; a status
        // reported by the transport alone (for example a consumer waiting for connection recovery) gets
        // a neutral summary and the transport's own description explains the cause.
        string description = (worstStatus, flowControlWorstStatus == worstStatus) switch
        {
            (BusStatus.Healthy, _) => "All endpoints are operating normally.",
            (BusStatus.Degraded, true) => "One or more endpoints are approaching capacity.",
            (BusStatus.Degraded, false) => "One or more endpoints are degraded.",
            (BusStatus.Unhealthy, true) => "One or more endpoints are at capacity.",
            (BusStatus.Unhealthy, false) => "One or more endpoints are unhealthy.",
            _ => "Unknown status.",
        };

        if (transportHealth is not null
            && transportWorstStatus != BusStatus.Healthy
            && !string.IsNullOrWhiteSpace(transportHealth.Description))
        {
            description = $"{description} {transportHealth.Description}";
        }

        return new BusHealthStatus(worstStatus, description, endpointStatuses);
    }

    // ── IBus delegation ───────────────────────────────────────────────────────

    public Guid BusId => _bus.BusId;
    public Uri Address => _bus.Address;

    public Task PublishAsync<T>(T message, CancellationToken cancellationToken = default) where T : class
        => _bus.PublishAsync(message, cancellationToken);

    public Task PublishAsync<T>(T message, IReadOnlyDictionary<string, string>? headers,
        CancellationToken cancellationToken = default) where T : class
        => _bus.PublishAsync(message, headers, cancellationToken);

    public Task PublishRawAsync(ReadOnlyMemory<byte> payload, string contentType, CancellationToken cancellationToken = default)
        => _bus.PublishRawAsync(payload, contentType, cancellationToken);

    public Task<ISendEndpoint> GetSendEndpoint(Uri address, CancellationToken cancellationToken = default)
        => _bus.GetSendEndpoint(address, cancellationToken);

    public ValueTask<IRequestClient<T>> CreateRequestClientAsync<T>(
        CancellationToken cancellationToken = default) where T : class
        => _bus.CreateRequestClientAsync<T>(cancellationToken);

    public IDisposable ConnectReceiveEndpoint(string queueName, Action<IReceiveEndpointConfigurator> configure)
        => _bus.ConnectReceiveEndpoint(queueName, configure);

    // ── IAsyncDisposable / IDisposable ────────────────────────────────────────

    public async ValueTask DisposeAsync()
    {
        // Without StopAsync (a host disposes the services when its start fails) the consumers are still running. They
        // must not take further messages, and a message whose handler fails because the bus is closed goes back to the
        // transport only when its consumer is stopping. The wait is for that: a container closes the transport next.
        (CancellationTokenSource? consumeCts, Task[] consumeTasks) = TakeConsumers();
        if (consumeCts is not null)
        {
            await CancelConsumersAsync(consumeCts).ConfigureAwait(false);
            await CloseUnderConsumersAsync(consumeCts, WaitForConsumersAsync(consumeTasks)).ConfigureAwait(false);
        }

        await _bus.DisposeAsync().ConfigureAwait(false);
    }

    public void Dispose() => DisposeAsync().AsTask().GetAwaiter().GetResult();

    // ── Logger messages ───────────────────────────────────────────────────────

    [LoggerMessage(Level = LogLevel.Information, Message = "BareWire bus {BusId} starting.")]
    private static partial void LogBusStarting(ILogger logger, Guid busId);

    [LoggerMessage(Level = LogLevel.Information, Message = "BareWire bus {BusId} started.")]
    private static partial void LogBusStarted(ILogger logger, Guid busId);

    [LoggerMessage(Level = LogLevel.Information,
        Message = "Topology deployed: {ExchangeCount} exchange(s), {QueueCount} queue(s).")]
    private static partial void LogTopologyDeployed(ILogger logger, int exchangeCount, int queueCount);

    [LoggerMessage(Level = LogLevel.Information, Message = "BareWire bus {BusId} stopping.")]
    private static partial void LogBusStopping(ILogger logger, Guid busId);

    [LoggerMessage(Level = LogLevel.Information, Message = "BareWire bus {BusId} stopped.")]
    private static partial void LogBusStopped(ILogger logger, Guid busId);

    [LoggerMessage(Level = LogLevel.Error, Message = "Error during consume loop shutdown.")]
    private static partial void LogConsumeShutdownError(ILogger logger, Exception ex);

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "BareWire bus {BusId} closes before all its consumers have ended: the time limit of the stop was " +
                  "reached. Publishes of a handler that still runs fail, and its message is given back to the " +
                  "transport.")]
    private static partial void LogHandlersInterrupted(ILogger logger, Guid busId);

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "BareWire bus {BusId} stops without waiting any longer for a handler that did not end within " +
                  "{GraceMs:F0} ms after the bus was closed. Its message stays unsettled.")]
    private static partial void LogHandlersAbandoned(ILogger logger, Guid busId, double graceMs);

    [LoggerMessage(Level = LogLevel.Information,
        Message = "BareWire bus {BusId} draining in-flight messages before stopping consumers (limit {DrainTimeoutMs} ms).")]
    private static partial void LogDrainStarting(ILogger logger, Guid busId, double drainTimeoutMs);

    [LoggerMessage(Level = LogLevel.Information, Message = "BareWire bus {BusId} drained in {ElapsedMs} ms.")]
    private static partial void LogDrainCompleted(ILogger logger, Guid busId, double elapsedMs);

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "BareWire bus {BusId} drain did not complete within {DrainTimeoutMs} ms; remaining messages are not delivered.")]
    private static partial void LogDrainTimedOut(ILogger logger, Guid busId, double drainTimeoutMs);

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "BareWire bus {BusId} drain was cancelled by the stop token after {ElapsedMs} ms.")]
    private static partial void LogDrainCancelled(ILogger logger, Guid busId, double elapsedMs);

    [LoggerMessage(Level = LogLevel.Error, Message = "BareWire bus {BusId} drain failed; continuing shutdown.")]
    private static partial void LogDrainError(ILogger logger, Guid busId, Exception ex);
}
