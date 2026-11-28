using System.Buffers;
using System.Text;
using BenchmarkDotNet.Attributes;
using BareWire.Abstractions;
using BareWire.Abstractions.Configuration;
using BareWire.Abstractions.Observability;
using BareWire.Abstractions.Serialization;
using BareWire.Abstractions.Transport;
using BareWire.Bus;
using BareWire.FlowControl;
using BareWire.Transport.RabbitMQ;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using RabbitMQ.Client;

namespace BareWire.Benchmarks;

/// <summary>
/// Before/after comparison for endpoints that do not use delayed redelivery. The class is self-contained and
/// deliberately limited to types that also exist on the main branch, so the very same file can be compiled and
/// measured against both source trees.
/// </summary>
/// <remarks>
/// <para>
/// <see cref="RunnerConsumeAndAck_WithoutDelayedRedelivery"/> drives a <see cref="ReceiveEndpointRunner"/> over a
/// Core-only fake transport that does not advertise delayed redelivery, so the runner never creates the stage.
/// Allocation per message must be equal in both trees (within a few bytes); a per-message cost that appears only
/// in the newer tree is a regression of the feature for everyone who does not use it.
/// </para>
/// <para>
/// <see cref="NoiseReference_Fixed"/> is a fixed, allocation-free CPU workload that is identical in both trees. It
/// is not related to the code under test; a difference between the two trees in its time points to a drifting
/// machine rather than to a code change. Note that it detects clock and CPU drift only, not garbage collector or
/// memory drift.
/// </para>
/// <para>
/// Every message id and ordering key comes from a deterministic pool built in <see cref="Setup"/> from a seeded
/// generator, so every benchmark process sees the same sequence and the ordered lanes get the same distribution.
/// </para>
/// </remarks>
[SimpleJob(launchCount: 1, warmupCount: 3, iterationCount: 15)]
[MemoryDiagnoser(displayGenColumns: true)]
#pragma warning disable CA1001 // BenchmarkDotNet lifecycle: disposal is handled by [GlobalCleanup].
public class DelayedRedeliveryNoRegressionBenchmarks
#pragma warning restore CA1001
{
    private const int MessageCount = 10_000;
    private const int KeyPoolSize = 64;
    private const int Lanes = 4;
    private const int NoiseIterations = 160_000_000;
    private const ulong NoiseSeed = 0x9E3779B97F4A7C15UL;
    private const int DeterministicSeed = 20261128;
    private const string EndpointName = "bench-delayed-redelivery-no-regression";
    private const string KeyHeader = "x-ordering-key";

    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(30);

    private readonly ulong _noiseSeed = NoiseSeed;

    private InboundMessage[] _messages = null!;
    private ServiceProvider _provider = null!;
    private CompletionTracker _tracker = null!;
    private RabbitMqHeaderMapper _mapper = null!;
    private BasicProperties _firstDeliveryProperties = null!;

    private CoreOnlyTransportAdapter? _adapter;
    private ReceiveEndpointRunner? _runner;
    private CancellationTokenSource? _cts;

    /// <summary>
    /// Gets or sets a value indicating whether the endpoint runs per-key ordered dispatch
    /// (<see langword="true"/>: local partitioned, four lanes) or the sequential pump (<see langword="false"/>).
    /// </summary>
    [Params(false, true)]
    public bool Ordered { get; set; }

    /// <summary>Builds the message table, the service provider and the header-mapping input once.</summary>
    [GlobalSetup]
    public void Setup()
    {
        Guid[] ids = CreateDeterministicGuids(MessageCount + KeyPoolSize);
        string[] keys = new string[KeyPoolSize];
        for (int i = 0; i < keys.Length; i++)
        {
            keys[i] = ids[MessageCount + i].ToString();
        }

        var body = new ReadOnlySequence<byte>(
            Encoding.UTF8.GetBytes("""{"Id":"order-bench-001","Amount":99.99,"Currency":"USD"}"""));

        var messages = new InboundMessage[MessageCount];
        for (int i = 0; i < messages.Length; i++)
        {
            string messageId = ids[i].ToString();
            var headers = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["message-id"] = messageId,
                ["correlation-id"] = messageId,
                ["content-type"] = "application/json",
                [KeyHeader] = keys[i % KeyPoolSize],
                ["x-tenant-id"] = "acme-corp",
            };

            // Built without a pooled buffer: re-enqueueing the same instances every iteration is safe.
            messages[i] = new InboundMessage(messageId, headers, body, deliveryTag: (ulong)i);
        }

        _messages = messages;
        _tracker = new CompletionTracker();

        var services = new ServiceCollection();
        services.AddSingleton(_tracker);
        services.AddScoped<BenchmarkRawConsumer>();
        _provider = services.BuildServiceProvider();

        _mapper = new RabbitMqHeaderMapper(config: null);
        _firstDeliveryProperties = new BasicProperties
        {
            MessageId = ids[0].ToString(),
            CorrelationId = ids[1].ToString(),
            ContentType = "application/json",
            Type = "OrderCreated",
            Headers = new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["traceparent"] = Utf8("00-4bf92f3577b34da6a3ce929d0e0e4736-00f067aa0ba902b7-01"),
                ["x-tenant-id"] = Utf8("acme-corp"),
                ["x-environment"] = Utf8("production"),
                ["x-region"] = Utf8("eu-west-1"),
                ["x-version"] = Utf8("2"),
            },
        };
    }

    /// <summary>Disposes the service provider.</summary>
    [GlobalCleanup]
    public void Cleanup() => _provider?.Dispose();

    /// <summary>
    /// Creates the adapter, enqueues every message and builds the runner, all outside the measured region.
    /// </summary>
    [IterationSetup(Target = nameof(RunnerConsumeAndAck_WithoutDelayedRedelivery))]
    public void PrepareRunner()
    {
        _tracker.Reset();
        _adapter = new CoreOnlyTransportAdapter(consumeCapacity: MessageCount);
        foreach (InboundMessage message in _messages)
        {
            if (!_adapter.TryEnqueue(message))
            {
                throw new InvalidOperationException(
                    "CoreOnlyTransportAdapter rejected an enqueue - its capacity must be at least the message count.");
            }
        }

        EndpointBinding binding = Ordered
            ? new EndpointBinding
            {
                EndpointName = EndpointName,
                PrefetchCount = 64,
                ConcurrentMessageLimit = Lanes,
                Ordering = new BenchmarkOrdering(KeyHeader, Lanes),
                RawConsumers = [typeof(BenchmarkRawConsumer)],
            }
            : new EndpointBinding
            {
                EndpointName = EndpointName,
                PrefetchCount = 64,
                ConcurrentMessageLimit = 1,
                RawConsumers = [typeof(BenchmarkRawConsumer)],
            };

        _runner = new ReceiveEndpointRunner(
            binding,
            _adapter,
            new BenchmarkDeserializerResolver(),
            new BenchmarkPublishEndpoint(),
            new BenchmarkSendEndpointProvider(),
            _provider.GetRequiredService<IServiceScopeFactory>(),
            new FlowController(NullLogger<FlowController>.Instance),
            new NullInstrumentation(),
            NullLogger<ReceiveEndpointRunner>.Instance);

        _cts = new CancellationTokenSource();
    }

    /// <summary>Releases the per-iteration cancellation source.</summary>
    [IterationCleanup(Target = nameof(RunnerConsumeAndAck_WithoutDelayedRedelivery))]
    public void CleanupRunner()
    {
        _cts?.Dispose();
        _cts = null;
        _runner = null;
        _adapter = null;
    }

    /// <summary>
    /// Consumes and acknowledges every message through the runner on an endpoint without delayed redelivery.
    /// Reported per message.
    /// </summary>
    /// <exception cref="InvalidOperationException">
    /// The consumer was not invoked exactly once per message, so the measurement is not valid.
    /// </exception>
    [Benchmark(OperationsPerInvoke = MessageCount)]
    public async Task RunnerConsumeAndAck_WithoutDelayedRedelivery()
    {
        ReceiveEndpointRunner runner = _runner!;
        CoreOnlyTransportAdapter adapter = _adapter!;
        CancellationToken token = _cts!.Token;

        Task runTask = runner.RunAsync(token);

        await adapter.WaitForSettledAsync(MessageCount, token).ConfigureAwait(false);
        await _cts.CancelAsync().ConfigureAwait(false);

        try
        {
            await runTask.WaitAsync(Deadline).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Expected: cancellation stops the consume loop.
        }

        int consumed = _tracker.Count;
        if (consumed != MessageCount)
        {
            throw new InvalidOperationException(
                $"Expected {MessageCount} consumer invocations but observed {consumed}.");
        }
    }

    /// <summary>
    /// Maps the AMQP properties of a first delivery to BareWire headers. The mapper is the receive-side entry point
    /// of the RabbitMQ transport; it has no per-message state of its own.
    /// </summary>
    /// <returns>The mapped headers.</returns>
    [Benchmark]
    public Dictionary<string, string> RabbitMqMapInbound_FirstDelivery() =>
        _mapper.MapInbound(_firstDeliveryProperties);

    /// <summary>
    /// A fixed, allocation-free, dependency-chained integer workload of well over 100 ms, identical in every source
    /// tree. It exists only to reveal a drifting machine between two measurement runs.
    /// </summary>
    /// <returns>The final state, so the loop cannot be removed.</returns>
    [Benchmark]
    public ulong NoiseReference_Fixed()
    {
        ulong state = _noiseSeed;
        for (int i = 0; i < NoiseIterations; i++)
        {
            state = (state * 6364136223846793005UL) + 1442695040888963407UL;
            state ^= state >> 29;
        }

        return state;
    }

    private static byte[] Utf8(string value) => Encoding.UTF8.GetBytes(value);

    private static Guid[] CreateDeterministicGuids(int count)
    {
        var random = new Random(DeterministicSeed);
        Span<byte> bytes = stackalloc byte[16];
        var result = new Guid[count];
        for (int i = 0; i < result.Length; i++)
        {
            random.NextBytes(bytes);
            result[i] = new Guid(bytes);
        }

        return result;
    }

    /// <summary>Counts consumer invocations.</summary>
    private sealed class CompletionTracker
    {
        private int _count;

        internal int Count => Volatile.Read(ref _count);

        internal void Record() => Interlocked.Increment(ref _count);

        internal void Reset() => Volatile.Write(ref _count, 0);
    }

    /// <summary>No-op raw consumer: records the invocation and completes.</summary>
    private sealed class BenchmarkRawConsumer(CompletionTracker tracker) : IRawConsumer
    {
        public Task ConsumeAsync(RawConsumeContext context)
        {
            tracker.Record();
            return Task.CompletedTask;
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
            => throw new NotSupportedException("The consume benchmark never sends.");
    }
}
