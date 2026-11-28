using System.Buffers;
using System.Diagnostics;
using System.Globalization;
using BareWire.Abstractions;
using BareWire.Abstractions.Configuration;
using BareWire.Abstractions.Observability;
using BareWire.Abstractions.Pipeline;
using BareWire.Abstractions.Serialization;
using BareWire.Abstractions.Transport;
using BareWire.Bus;
using BareWire.DelayedRedelivery;
using BareWire.FlowControl;
using BareWire.Outbox;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace BareWire.Benchmarks;

/// <summary>Deterministic pool of identifiers shared by the delayed redelivery benchmarks.</summary>
/// <remarks>
/// The same seed produces the same sequence in every benchmark process, so every run sees identical message
/// identifiers and an identical distribution of ordering keys over the lanes. The pool is built during setup and
/// never in a measured region.
/// </remarks>
internal static class DeterministicMessageIds
{
    /// <summary>The seed of the generator.</summary>
    internal const int Seed = 20261128;

    /// <summary>Builds <paramref name="count"/> identifiers from the seeded generator.</summary>
    /// <param name="count">The number of identifiers.</param>
    /// <returns>The identifiers, in a fixed order.</returns>
    internal static Guid[] Create(int count)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(count);

        var random = new Random(Seed);
        Span<byte> bytes = stackalloc byte[16];
        var result = new Guid[count];
        for (int i = 0; i < result.Length; i++)
        {
            random.NextBytes(bytes);
            result[i] = new Guid(bytes);
        }

        return result;
    }
}

/// <summary>The headers a message carries when it arrives, which decide the context items the runner writes.</summary>
internal enum DelayedRedeliveryHeaderShape
{
    /// <summary>A first delivery: no redelivery headers at all.</summary>
    FirstDelivery,

    /// <summary>A redelivered copy: only the level counter, as a real copy carries it.</summary>
    RedeliveredCopy,

    /// <summary>A broker requeue: only the broker redelivered flag, with a level counter of zero.</summary>
    BrokerRequeue,
}

/// <summary>Describes one benchmark variant for <see cref="DelayedRedeliveryBenchmarkHarness"/>.</summary>
internal sealed record DelayedRedeliveryBenchmarkOptions
{
    /// <summary>Gets the number of original messages per iteration.</summary>
    internal int MessageCount { get; init; } = 10_000;

    /// <summary>Gets a value indicating whether the endpoint has a delayed redelivery policy (two levels).</summary>
    internal bool StageActive { get; init; }

    /// <summary>Gets a value indicating whether the consumer throws on every delivery.</summary>
    internal bool Fails { get; init; }

    /// <summary>Gets a value indicating whether the transport enqueues the redelivered copies.</summary>
    internal bool ReinsertCopies { get; init; }

    /// <summary>Gets a value indicating whether the endpoint dispatches per key on four lanes.</summary>
    internal bool Ordered { get; init; }

    /// <summary>Gets a value indicating whether the in-memory outbox middleware wraps the consumer.</summary>
    internal bool WithOutbox { get; init; }

    /// <summary>Gets a value indicating whether the runner uses the counting instrumentation.</summary>
    internal bool CountingInstrumentation { get; init; }

    /// <summary>Gets the simulated confirm round trip of a redelivery request, in milliseconds.</summary>
    internal int ConfirmDelayMs { get; init; }

    /// <summary>Gets the headers of the original messages.</summary>
    internal DelayedRedeliveryHeaderShape Shape { get; init; } = DelayedRedeliveryHeaderShape.FirstDelivery;

    /// <summary>Gets the longest time a run waits for all settlements.</summary>
    internal TimeSpan Deadline { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>Gets a value indicating whether a middleware records the shape of the items dictionary.</summary>
    internal bool Probe { get; init; }
}

/// <summary>
/// Builds a <c>ReceiveEndpointRunner</c> over <see cref="DelayedRedeliveryBenchmarkTransport"/> for one
/// benchmark variant. Everything expensive is built once in the constructor; the per-iteration steps only create
/// the transport and the runner, and the measured step only runs them.
/// </summary>
internal sealed class DelayedRedeliveryBenchmarkHarness : IDisposable
{
    private const string EndpointName = "bench-delayed-redelivery";
    private const string KeyHeader = "x-ordering-key";
    private const int KeyPoolSize = 64;
    private const int Lanes = 4;
    private const int LevelCount = 2;

    private readonly DelayedRedeliveryBenchmarkOptions _options;
    private readonly InboundMessage[] _messages;
    private readonly InboundMessage[][]? _copies;
    private readonly ServiceProvider _provider;
    private readonly InMemoryOutboxStore? _outboxStore;
    private readonly ItemsProbeMiddleware? _probe;
    private readonly DelayedRedeliveryPolicy? _policy;
    private readonly IBareWireInstrumentation _instrumentation;
    private readonly BenchmarkTracker _tracker;
    private readonly int _expectedSettlements;
    private readonly int _expectedRedeliveries;

    private DelayedRedeliveryBenchmarkTransport? _transport;
    private ReceiveEndpointRunner? _runner;
    private CancellationTokenSource? _cts;

    /// <summary>Initializes a new instance of the <see cref="DelayedRedeliveryBenchmarkHarness"/> class.</summary>
    /// <param name="options">The variant to build.</param>
    internal DelayedRedeliveryBenchmarkHarness(DelayedRedeliveryBenchmarkOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        _options = options;

        int count = options.MessageCount;
        bool storm = options is { StageActive: true, Fails: true, ReinsertCopies: true };
        _expectedSettlements = storm ? count * (LevelCount + 1) : count;
        _expectedRedeliveries = !options.StageActive || !options.Fails
            ? 0
            : (storm ? count * LevelCount : count);

        Guid[] ids = DeterministicMessageIds.Create(count + KeyPoolSize);
        string[] keys = new string[KeyPoolSize];
        for (int i = 0; i < keys.Length; i++)
        {
            keys[i] = ids[count + i].ToString();
        }

        var body = new ReadOnlySequence<byte>(
            System.Text.Encoding.UTF8.GetBytes("""{"Id":"order-bench-001","Amount":99.99,"Currency":"USD"}"""));

        _messages = new InboundMessage[count];
        for (int i = 0; i < count; i++)
        {
            _messages[i] = BuildMessage(ids[i].ToString(), keys[i % KeyPoolSize], body, i, options.Shape, level: 0);
        }

        if (options.ReinsertCopies)
        {
            _copies = new InboundMessage[LevelCount][];
            for (int level = 1; level <= LevelCount; level++)
            {
                var copies = new InboundMessage[count];
                for (int i = 0; i < count; i++)
                {
                    copies[i] = BuildMessage(
                        ids[i].ToString(),
                        keys[i % KeyPoolSize],
                        body,
                        i,
                        DelayedRedeliveryHeaderShape.RedeliveredCopy,
                        level);
                }

                _copies[level - 1] = copies;
            }
        }

        if (options.StageActive)
        {
            _policy = new DelayedRedeliveryPolicy(
                intervals: [TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(5)],
                handledExceptions: [],
                ignoredExceptions: [],
                fullRetryEachCycle: false);
        }

        _tracker = new BenchmarkTracker();
        _instrumentation = options.CountingInstrumentation
            ? new DelayedRedeliveryCountingInstrumentation()
            : new NullInstrumentation();

        var services = new ServiceCollection();
        services.AddSingleton(_tracker);
        if (options.Fails)
        {
            services.AddScoped<BenchmarkFailingConsumer>();
        }
        else
        {
            services.AddScoped<BenchmarkSucceedingConsumer>();
        }

        if (options.WithOutbox)
        {
            _outboxStore = new InMemoryOutboxStore();
            services.AddSingleton<IMessageMiddleware>(
                new InMemoryOutboxMiddleware(_outboxStore, NullLogger<InMemoryOutboxMiddleware>.Instance));
        }

        if (options.Probe)
        {
            _probe = new ItemsProbeMiddleware();
            services.AddSingleton<IMessageMiddleware>(_probe);
        }

        _provider = services.BuildServiceProvider();
    }

    /// <summary>Gets the counting instrumentation, or <see langword="null"/> when the variant has none.</summary>
    internal DelayedRedeliveryCountingInstrumentation? CountingInstrumentation =>
        _instrumentation as DelayedRedeliveryCountingInstrumentation;

    /// <summary>
    /// Gets a one-line description of the context items dictionary the probe saw, or <see langword="null"/> when
    /// the probe was not enabled or has not seen a message yet.
    /// </summary>
    internal string? ProbeSummary => _probe?.Summary;

    /// <summary>
    /// Creates the transport, enqueues every original message and builds the runner. Call it from the iteration
    /// setup, never from a measured method.
    /// </summary>
    internal void PrepareIteration()
    {
        _tracker.Reset();
        _transport = new DelayedRedeliveryBenchmarkTransport(_expectedSettlements, _options.ConfirmDelayMs, _copies);
        foreach (InboundMessage message in _messages)
        {
            if (!_transport.TryEnqueue(message))
            {
                throw new InvalidOperationException(
                    "The benchmark transport rejected an enqueue - its capacity must cover every delivery.");
            }
        }

        EndpointBinding binding = new()
        {
            EndpointName = EndpointName,
            PrefetchCount = 64,
            ConcurrentMessageLimit = _options.Ordered ? Lanes : 1,
            Ordering = _options.Ordered ? new BenchmarkOrdering(KeyHeader, Lanes) : null,
            RawConsumers = [_options.Fails ? typeof(BenchmarkFailingConsumer) : typeof(BenchmarkSucceedingConsumer)],
        };

        _runner = new ReceiveEndpointRunner(
            binding,
            _transport,
            new BenchmarkDeserializerResolver(),
            new BenchmarkPublishEndpoint(),
            new BenchmarkSendEndpointProvider(),
            _provider.GetRequiredService<IServiceScopeFactory>(),
            new FlowController(NullLogger<FlowController>.Instance),
            _instrumentation,
            NullLogger<ReceiveEndpointRunner>.Instance,
            delayedRedeliveryPolicy: _policy);

        _cts = new CancellationTokenSource();
    }

    /// <summary>
    /// Runs the prepared iteration: consumes until every expected delivery is settled and checks the counts, so a
    /// broken run fails instead of reporting a fake number.
    /// </summary>
    /// <returns>A task that completes when the run was verified.</returns>
    /// <exception cref="InvalidOperationException">A count does not match the expectation of the variant.</exception>
    internal async Task RunIterationAsync()
    {
        DelayedRedeliveryBenchmarkTransport transport = _transport!;
        CancellationToken token = _cts!.Token;

        Task runTask = _runner!.RunAsync(token);
        Task settled = transport.WaitForSettledAsync(_expectedSettlements, _options.Deadline, token);

        Task first = await Task.WhenAny(settled, runTask).ConfigureAwait(false);
        if (ReferenceEquals(first, runTask))
        {
            await runTask.ConfigureAwait(false);
            throw new InvalidOperationException("The runner stopped before every delivery was settled.");
        }

        await settled.ConfigureAwait(false);
        await _cts.CancelAsync().ConfigureAwait(false);

        try
        {
            await runTask.WaitAsync(_options.Deadline).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Expected: cancellation stops the consume loop.
        }

        int consumed = _tracker.Count;
        if (transport.SettledCount != _expectedSettlements
            || transport.RedeliveryCount != _expectedRedeliveries
            || consumed != _expectedSettlements)
        {
            throw new InvalidOperationException(
                $"Expected {_expectedSettlements} settlements, {_expectedRedeliveries} redeliveries and " +
                $"{_expectedSettlements} consumer invocations but observed " +
                $"{transport.SettledCount}, {transport.RedeliveryCount} and {consumed}.");
        }
    }

    /// <summary>Releases the per-iteration objects. Call it from the iteration cleanup.</summary>
    internal void CleanupIteration()
    {
        _cts?.Dispose();
        _cts = null;
        _runner = null;
        _transport = null;
    }

    /// <inheritdoc />
    public void Dispose()
    {
        _cts?.Dispose();
        _provider.Dispose();
        if (_outboxStore is not null)
        {
            _outboxStore.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }

        (_instrumentation as IDisposable)?.Dispose();
    }

    private static InboundMessage BuildMessage(
        string messageId,
        string orderingKey,
        ReadOnlySequence<byte> body,
        int index,
        DelayedRedeliveryHeaderShape shape,
        int level)
    {
        var headers = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["message-id"] = messageId,
            ["correlation-id"] = messageId,
            ["content-type"] = "application/json",
            [KeyHeader] = orderingKey,
        };

        switch (shape)
        {
            case DelayedRedeliveryHeaderShape.RedeliveredCopy:
                int copyLevel = level == 0 ? 1 : level;
                headers[DelayedRedeliveryHeaders.Count] = copyLevel.ToString(CultureInfo.InvariantCulture);
                break;
            case DelayedRedeliveryHeaderShape.BrokerRequeue:
                headers["BW-Redelivered"] = "true";
                break;
        }

        // Built without a pooled buffer: re-enqueueing the same instances every iteration is safe. A copy keeps the
        // delivery tag of its original, which is how the transport finds the next copy of the same message.
        return new InboundMessage(messageId, headers, body, deliveryTag: (ulong)index);
    }

    /// <summary>Counts consumer invocations.</summary>
    private sealed class BenchmarkTracker
    {
        private int _count;

        internal int Count => Volatile.Read(ref _count);

        internal void Record() => Interlocked.Increment(ref _count);

        internal void Reset() => Volatile.Write(ref _count, 0);
    }

    /// <summary>Raw consumer that completes immediately.</summary>
    private sealed class BenchmarkSucceedingConsumer(BenchmarkTracker tracker) : IRawConsumer
    {
        public Task ConsumeAsync(RawConsumeContext context)
        {
            tracker.Record();
            return Task.CompletedTask;
        }
    }

    /// <summary>Raw consumer that fails on every delivery.</summary>
    private sealed class BenchmarkFailingConsumer(BenchmarkTracker tracker) : IRawConsumer
    {
        public Task ConsumeAsync(RawConsumeContext context)
        {
            tracker.Record();
            throw new InvalidOperationException("The benchmark consumer always fails.");
        }
    }

    /// <summary>Records the shape of the context items dictionary the first time a message reaches it.</summary>
    private sealed class ItemsProbeMiddleware : IMessageMiddleware
    {
        private string? _summary;

        internal string? Summary => Volatile.Read(ref _summary);

        public async Task InvokeAsync(MessageContext context, NextMiddleware nextMiddleware)
        {
            if (Volatile.Read(ref _summary) is null)
            {
                IDictionary<string, object?> items = context.Items;
                string summary = items is Dictionary<string, object?> dictionary
                    ? $"type=Dictionary keys={dictionary.Count} capacity={dictionary.EnsureCapacity(0)}"
                    : $"type={items.GetType().Name} keys={items.Count} capacity=unknown";
                Interlocked.CompareExchange(ref _summary, summary, null);
            }

            await nextMiddleware(context).ConfigureAwait(false);
        }
    }

    /// <summary>Minimal ordering configuration: local partitioned dispatch keyed by a message header.</summary>
    private sealed class BenchmarkOrdering(string headerName, int concurrency) : IConsumerOrderingConfiguration
    {
        public string? HeaderName { get; } = headerName;

        public Delegate? Selector => null;

        public Type? SelectorMessageType => null;

        public bool UseCorrelationId => false;

        public int? Concurrency { get; } = concurrency;

        public ConsumerOrderingStrategy Strategy => ConsumerOrderingStrategy.LocalPartitioned;

        public TransportAffinity TransportAffinity => TransportAffinity.None;

        public int MaxDeliveryAttempts => 0;
    }

    private sealed class BenchmarkDeserializerResolver : IDeserializerResolver
    {
        private static readonly BenchmarkMessageDeserializer s_instance = new();

        public IMessageDeserializer Resolve(string? contentType) => s_instance;
    }

    private sealed class BenchmarkMessageDeserializer : IMessageDeserializer
    {
        public string ContentType => "application/octet-stream";

        public T? Deserialize<T>(ReadOnlySequence<byte> data) where T : class => null;
    }

    private sealed class BenchmarkPublishEndpoint : IPublishEndpoint
    {
        public Task PublishAsync<T>(T message, CancellationToken cancellationToken = default)
            where T : class
            => Task.CompletedTask;

        public Task PublishAsync<T>(
            T message,
            IReadOnlyDictionary<string, string>? headers,
            CancellationToken cancellationToken = default)
            where T : class
            => Task.CompletedTask;

        public Task PublishRawAsync(
            ReadOnlyMemory<byte> payload,
            string contentType,
            CancellationToken cancellationToken = default)
            => Task.CompletedTask;
    }

    private sealed class BenchmarkSendEndpointProvider : ISendEndpointProvider
    {
        public Task<ISendEndpoint> GetSendEndpoint(Uri address, CancellationToken cancellationToken = default)
            => throw new NotSupportedException("The delayed redelivery benchmarks never send.");
    }
}

/// <summary>
/// An <see cref="IBareWireInstrumentation"/> that counts every call and starts real activities from a private
/// source, so an <see cref="ActivityListener"/> sees a consume span that the redelivery stage span can link to.
/// The counters are the evidence that the instrumented path was active during a measurement.
/// </summary>
internal sealed class DelayedRedeliveryCountingInstrumentation : IBareWireInstrumentation, IDisposable
{
    /// <summary>The name of the activity source the counting instrumentation starts activities from.</summary>
    internal const string SourceName = "BareWire.Benchmarks.DelayedRedelivery";

    private readonly ActivitySource _source = new(SourceName);

    private long _publishActivities;
    private long _consumeActivities;
    private long _sagaTransitionActivities;
    private long _extractTraceContextCalls;
    private long _publishes;
    private long _consumes;
    private long _failures;
    private long _retryAttempts;
    private long _deadLetters;
    private long _inflightChanges;
    private long _publishPendingChanges;
    private long _publishRejections;
    private long _publishInterceptions;
    private long _delayedRedeliveries;
    private long _delayedRedeliveriesExhausted;
    private long _delayedRedeliveriesFailed;
    private long _delayedRedeliveriesDeferred;
    private long _injectTraceContextCalls;

    /// <summary>Gets the number of publish activities started.</summary>
    internal long PublishActivities => Interlocked.Read(ref _publishActivities);

    /// <summary>Gets the number of consume activities started.</summary>
    internal long ConsumeActivities => Interlocked.Read(ref _consumeActivities);

    /// <summary>Gets the number of saga transition activities started.</summary>
    internal long SagaTransitionActivities => Interlocked.Read(ref _sagaTransitionActivities);

    /// <summary>Gets the number of trace context extractions.</summary>
    internal long ExtractTraceContextCalls => Interlocked.Read(ref _extractTraceContextCalls);

    /// <summary>Gets the number of recorded publishes.</summary>
    internal long Publishes => Interlocked.Read(ref _publishes);

    /// <summary>Gets the number of recorded consumes.</summary>
    internal long Consumes => Interlocked.Read(ref _consumes);

    /// <summary>Gets the number of recorded failures.</summary>
    internal long Failures => Interlocked.Read(ref _failures);

    /// <summary>Gets the number of recorded retry attempts.</summary>
    internal long RetryAttempts => Interlocked.Read(ref _retryAttempts);

    /// <summary>Gets the number of recorded dead letters.</summary>
    internal long DeadLetters => Interlocked.Read(ref _deadLetters);

    /// <summary>Gets the number of recorded in-flight changes.</summary>
    internal long InflightChanges => Interlocked.Read(ref _inflightChanges);

    /// <summary>Gets the number of recorded publish-pending changes.</summary>
    internal long PublishPendingChanges => Interlocked.Read(ref _publishPendingChanges);

    /// <summary>Gets the number of recorded publish rejections.</summary>
    internal long PublishRejections => Interlocked.Read(ref _publishRejections);

    /// <summary>Gets the number of recorded intercepted publishes.</summary>
    internal long PublishInterceptions => Interlocked.Read(ref _publishInterceptions);

    /// <summary>Gets the number of recorded delayed redeliveries.</summary>
    internal long DelayedRedeliveries => Interlocked.Read(ref _delayedRedeliveries);

    /// <summary>Gets the number of recorded exhausted delayed redeliveries.</summary>
    internal long DelayedRedeliveriesExhausted => Interlocked.Read(ref _delayedRedeliveriesExhausted);

    /// <summary>Gets the number of recorded failed delayed redeliveries.</summary>
    internal long DelayedRedeliveriesFailed => Interlocked.Read(ref _delayedRedeliveriesFailed);

    /// <summary>Gets the number of recorded deferred delayed redeliveries.</summary>
    internal long DelayedRedeliveriesDeferred => Interlocked.Read(ref _delayedRedeliveriesDeferred);

    /// <summary>Gets the number of trace context injections.</summary>
    internal long InjectTraceContextCalls => Interlocked.Read(ref _injectTraceContextCalls);

    /// <summary>Formats every counter on one line, for the benchmark log.</summary>
    /// <returns>The counters as <c>name=value</c> pairs.</returns>
    internal string Summarize() => string.Create(
        CultureInfo.InvariantCulture,
        $"consumeActivities={ConsumeActivities} publishActivities={PublishActivities} " +
        $"sagaTransitionActivities={SagaTransitionActivities} extractTraceContext={ExtractTraceContextCalls} " +
        $"publishes={Publishes} consumes={Consumes} failures={Failures} retryAttempts={RetryAttempts} " +
        $"deadLetters={DeadLetters} inflightChanges={InflightChanges} publishPending={PublishPendingChanges} " +
        $"publishRejected={PublishRejections} publishIntercepted={PublishInterceptions} " +
        $"delayedRedeliveries={DelayedRedeliveries} delayedExhausted={DelayedRedeliveriesExhausted} " +
        $"delayedFailed={DelayedRedeliveriesFailed} delayedDeferred={DelayedRedeliveriesDeferred} " +
        $"injectTraceContext={InjectTraceContextCalls}");

    /// <inheritdoc />
    public Activity? StartPublishActivity(string messageType, string destination, Guid messageId)
    {
        Interlocked.Increment(ref _publishActivities);
        return _source.StartActivity("publish", ActivityKind.Producer);
    }

    /// <inheritdoc />
    public Activity? StartConsumeActivity(
        string messageType,
        string endpoint,
        Guid messageId,
        IReadOnlyDictionary<string, string> headers)
    {
        Interlocked.Increment(ref _consumeActivities);
        return _source.StartActivity("consume", ActivityKind.Consumer);
    }

    /// <inheritdoc />
    public Activity? StartSagaTransitionActivity(string sagaType, string stateFrom, string stateTo, Guid correlationId)
    {
        Interlocked.Increment(ref _sagaTransitionActivities);
        return _source.StartActivity("saga", ActivityKind.Internal);
    }

    /// <inheritdoc />
    public Activity? ExtractTraceContext(IReadOnlyDictionary<string, string> headers, string operationName)
    {
        Interlocked.Increment(ref _extractTraceContextCalls);
        return _source.StartActivity(operationName, ActivityKind.Internal);
    }

    /// <inheritdoc />
    public void RecordPublish(string endpoint, string messageType, int messageSize) =>
        Interlocked.Increment(ref _publishes);

    /// <inheritdoc />
    public void RecordConsume(string endpoint, string messageType, double durationMs, int messageSize) =>
        Interlocked.Increment(ref _consumes);

    /// <inheritdoc />
    public void RecordFailure(string endpoint, string messageType, string errorType) =>
        Interlocked.Increment(ref _failures);

    /// <inheritdoc />
    public void RecordRetryAttempt(string endpoint, string messageType, string errorType) =>
        Interlocked.Increment(ref _retryAttempts);

    /// <inheritdoc />
    public void RecordDeadLetter(string endpoint, string messageType) =>
        Interlocked.Increment(ref _deadLetters);

    /// <inheritdoc />
    public void RecordInflight(string endpoint, string messageType, int delta, int bytesDelta) =>
        Interlocked.Increment(ref _inflightChanges);

    /// <inheritdoc />
    public void RecordPublishPending(string endpoint, int delta) =>
        Interlocked.Increment(ref _publishPendingChanges);

    /// <inheritdoc />
    public void RecordPublishRejected(string endpoint, string messageType) =>
        Interlocked.Increment(ref _publishRejections);

    /// <inheritdoc />
    public void RecordPublishIntercepted(string endpoint, string messageType) =>
        Interlocked.Increment(ref _publishInterceptions);

    /// <inheritdoc />
    public void RecordDelayedRedelivery(string endpoint, string messageType, int level, string errorType) =>
        Interlocked.Increment(ref _delayedRedeliveries);

    /// <inheritdoc />
    public void RecordDelayedRedeliveryExhausted(string endpoint, string messageType, string errorType) =>
        Interlocked.Increment(ref _delayedRedeliveriesExhausted);

    /// <inheritdoc />
    public void RecordDelayedRedeliveryFailed(string endpoint, string reason) =>
        Interlocked.Increment(ref _delayedRedeliveriesFailed);

    /// <inheritdoc />
    public void RecordDelayedRedeliveryDeferred(string endpoint, string reason) =>
        Interlocked.Increment(ref _delayedRedeliveriesDeferred);

    /// <inheritdoc />
    public void InjectTraceContext(Activity? activity, IDictionary<string, string> headers) =>
        Interlocked.Increment(ref _injectTraceContextCalls);

    /// <inheritdoc />
    public void Dispose() => _source.Dispose();
}
