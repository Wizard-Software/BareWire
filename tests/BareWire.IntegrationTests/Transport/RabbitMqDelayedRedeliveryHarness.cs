using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Globalization;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Text.Json;
using BareWire.Abstractions;
using BareWire.Abstractions.Configuration;
using BareWire.Abstractions.Topology;
using BareWire.Abstractions.Transport;
using BareWire.Bus;
using BareWire.IntegrationTests.Outbox;
using BareWire.Observability;
using BareWire.Serialization.Json;
using BareWire.Transport.RabbitMQ;
using BareWire.Transport.RabbitMQ.Internal;
using BareWire.Transport.RabbitMQ.Topology;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using RabbitMQ.Client;
using RabbitMQ.Client.Exceptions;

namespace BareWire.IntegrationTests.Transport;

// ── Collection ──────────────────────────────────────────────────────────────────

/// <summary>
/// xUnit collection that makes every RabbitMQ delayed redelivery test class share ONE <see cref="AspireFixture"/>
/// (one AppHost, one broker container) and run sequentially. Not named "...Collection" (CA1711).
/// </summary>
[CollectionDefinition(Name)]
public sealed class RabbitMqDelayedRedeliveryIsolation : ICollectionFixture<AspireFixture>
{
    /// <summary>The collection name every delayed redelivery test class opts into via <c>[Collection(Name)]</c>.</summary>
    public const string Name = "RabbitMqDelayedRedelivery";
}

// ── Message, failure, scenario ──────────────────────────────────────────────────

/// <summary>The message the delayed redelivery scenarios publish (always raw, never through <c>IBus</c>).</summary>
/// <param name="Id">Identifies the message; the AMQP <c>MessageId</c> of the publication.</param>
/// <param name="Key">The ordering key; published as the <c>dr-key</c> AMQP header.</param>
public sealed record DrPing(string Id, string Key);

/// <summary>The failure a scenario consumer throws on purpose.</summary>
/// <param name="message">The failure description.</param>
public sealed class DrSimulatedFailureException(string message) : Exception(message);

/// <summary>One recorded delivery to the scenario consumer.</summary>
/// <param name="Seq">Global event number inside the scenario, assigned under the same lock as the recording.</param>
/// <param name="Attempt">Ordinal number of this delivery for its <paramref name="Id"/> (1-based).</param>
/// <param name="RedeliveryCount">Value of <c>BW-DelayedRedeliveryCount</c>, or 0 when the header is absent.</param>
/// <param name="Id">The <see cref="DrPing.Id"/> of the delivered message.</param>
/// <param name="Succeeded">Whether the consumer completed without throwing.</param>
/// <param name="At">Time since the scenario was created (monotonic clock).</param>
/// <param name="Headers">A copy of the inbound headers.</param>
public sealed record DrDelivery(
    long Seq,
    int Attempt,
    int RedeliveryCount,
    string Id,
    bool Succeeded,
    TimeSpan At,
    IReadOnlyDictionary<string, string> Headers);

/// <summary>
/// Thread-safe recorder and decision point shared (as a DI singleton) by the scenario consumer: it numbers every
/// delivery, decides whether it fails and exposes snapshots plus a bounded polling wait.
/// </summary>
public sealed class DrScenario
{
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(50);

    private readonly object _gate = new();
    private readonly List<DrDelivery> _deliveries = [];
    private readonly Dictionary<string, int> _attempts = new(StringComparer.Ordinal);
    private readonly long _startedAt = Stopwatch.GetTimestamp();
    private long _seq;
    private volatile Func<DrDelivery, bool> _shouldFail = static _ => false;

    /// <summary>
    /// Gets or sets the failure decision. It runs under the scenario lock, so it must be quick, must not block and
    /// must not call back into this scenario. The delivery passed in has <see cref="DrDelivery.Succeeded"/> unset.
    /// </summary>
    public Func<DrDelivery, bool> ShouldFail
    {
        get => _shouldFail;
        set => _shouldFail = value ?? throw new ArgumentNullException(nameof(value));
    }

    /// <summary>Gets a snapshot of every delivery in arrival order.</summary>
    public IReadOnlyList<DrDelivery> Deliveries
    {
        get
        {
            lock (_gate)
            {
                return [.. _deliveries];
            }
        }
    }

    /// <summary>Gets a snapshot of the deliveries that succeeded, in arrival order.</summary>
    public IReadOnlyList<DrDelivery> Successes
    {
        get
        {
            lock (_gate)
            {
                return [.. _deliveries.Where(d => d.Succeeded)];
            }
        }
    }

    /// <summary>Polls <paramref name="condition"/> until it holds or <paramref name="timeout"/> elapses.</summary>
    /// <param name="condition">The condition, evaluated against this scenario (never under the lock).</param>
    /// <param name="timeout">The upper bound of the wait.</param>
    /// <param name="ct">The test token.</param>
    /// <returns><see langword="true"/> when the condition held within the limit.</returns>
    public async Task<bool> WaitForAsync(Func<DrScenario, bool> condition, TimeSpan timeout, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(condition);

        long started = Stopwatch.GetTimestamp();
        while (true)
        {
            if (condition(this))
            {
                return true;
            }

            if (Stopwatch.GetElapsedTime(started) >= timeout)
            {
                return false;
            }

            await Task.Delay(PollInterval, ct);
        }
    }

    /// <summary>Records one delivery and returns whether the consumer must fail it.</summary>
    internal bool Record(string id, IReadOnlyDictionary<string, string> headers)
    {
        int redeliveryCount = headers.TryGetValue(DelayedRedeliveryHeaders.Count, out string? raw)
            && int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed)
                ? parsed
                : 0;
        var copy = new Dictionary<string, string>(headers, StringComparer.Ordinal);

        lock (_gate)
        {
            long seq = ++_seq;
            int attempt = _attempts.GetValueOrDefault(id) + 1;
            _attempts[id] = attempt;

            var tentative = new DrDelivery(
                seq, attempt, redeliveryCount, id, Succeeded: false, Stopwatch.GetElapsedTime(_startedAt), copy);
            bool fail = _shouldFail(tentative);
            _deliveries.Add(tentative with { Succeeded = !fail });
            return fail;
        }
    }
}

/// <summary>Consumer that delegates its outcome to the <see cref="DrScenario"/> singleton.</summary>
/// <param name="scenario">The scenario of the running bus.</param>
public sealed class DrScenarioConsumer(DrScenario scenario) : IConsumer<DrPing>
{
    /// <inheritdoc />
    public Task ConsumeAsync(ConsumeContext<DrPing> context)
    {
        ArgumentNullException.ThrowIfNull(context);

        if (scenario.Record(context.Message.Id, context.Headers))
        {
            throw new DrSimulatedFailureException("Scenario failure (test)");
        }

        return Task.CompletedTask;
    }
}

// ── Topology, options, bus ──────────────────────────────────────────────────────

/// <summary>Names and attributes of the queues one scenario uses.</summary>
/// <param name="SourceQueue">The endpoint (source) queue.</param>
/// <param name="DeadLetterQueue">The queue the source dead-letters into.</param>
/// <param name="Intervals">The level intervals.</param>
/// <param name="LevelMaxLength">The <c>MaxLength</c> of every level queue, or null for none.</param>
/// <param name="LevelMaxLengthBytes">The <c>MaxLengthBytes</c> of every level queue, or null for none.</param>
/// <param name="SourceDropHead">Whether the source queue is declared with <c>x-overflow: drop-head</c>.</param>
/// <param name="ExtraQueues">Additional classic queues declared in the topology (and cleaned up).</param>
internal sealed record DrTopology(
    string SourceQueue,
    string DeadLetterQueue,
    IReadOnlyList<TimeSpan> Intervals,
    long? LevelMaxLength,
    long? LevelMaxLengthBytes = null,
    bool SourceDropHead = false,
    IReadOnlyList<string>? ExtraQueues = null)
{
    /// <summary>Gets the level queue names, one per interval.</summary>
    public IReadOnlyList<string> LevelQueues =>
        [.. Intervals.Select(i => DelayedRedeliveryQueueName.Format(SourceQueue, i))];
}

/// <summary>Knobs of <see cref="RabbitMqDelayedRedeliveryHarness.StartBusAsync"/>.</summary>
internal sealed record DrBusOptions
{
    /// <summary>Gets a callback run on the adapter after the host is built and before it starts (test seams).</summary>
    public Action<RabbitMqTransportAdapter>? ConfigureAdapter { get; init; }

    /// <summary>Gets the confirm timeout; <see langword="null"/> means 5 s.</summary>
    public TimeSpan? ConfirmTimeout { get; init; }

    /// <summary>Gets whether the topology declares the delayed redelivery level queues.</summary>
    public bool DeclareDelayedRedelivery { get; init; } = true;

    /// <summary>Gets whether the endpoint orders by the <c>dr-key</c> header on a local partitioned lane set.</summary>
    public bool OrderedByKey { get; init; }

    /// <summary>Gets whether the bus deploys only the source and dead-letter queues (own topology declaration).</summary>
    public bool BusTopologyWithoutLevelQueues { get; init; }
}

/// <summary>A running bus of one scenario with its metrics recorder.</summary>
/// <param name="host">The started host.</param>
/// <param name="metrics">The metrics recorder narrowed to the scenario endpoint and this host.</param>
internal sealed class DrBus(IHost host, DelayedRedeliveryMetricsRecorder metrics) : IAsyncDisposable
{
    private static readonly TimeSpan StopTimeout = TimeSpan.FromSeconds(15);

    private int _disposed;

    /// <summary>Gets the running host.</summary>
    public IHost Host { get; } = host;

    /// <summary>Gets the metrics recorder (see <see cref="DelayedRedeliveryMetricsRecorder"/>).</summary>
    public DelayedRedeliveryMetricsRecorder Metrics { get; } = metrics;

    /// <summary>Gets the RabbitMQ adapter of the host.</summary>
    public RabbitMqTransportAdapter Adapter =>
        (RabbitMqTransportAdapter)Host.Services.GetRequiredService<ITransportAdapter>();

    /// <summary>
    /// Waits, bounded, until <paramref name="instrument"/> reached at least <paramref name="expected"/>: a metric is
    /// recorded after the broker event it describes and may lag behind a queue counter.
    /// </summary>
    /// <returns><see langword="true"/> when the count was reached within <paramref name="timeout"/>.</returns>
    public async Task<bool> WaitForMetricAsync(
        string instrument,
        long expected,
        TimeSpan timeout,
        CancellationToken ct,
        string? reason = null,
        int? level = null)
    {
        long started = Stopwatch.GetTimestamp();
        while (true)
        {
            if (Metrics.Count(instrument, reason, level: level) >= expected)
            {
                return true;
            }

            if (Stopwatch.GetElapsedTime(started) >= timeout)
            {
                return false;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(50), ct);
        }
    }

    /// <summary>Stops the host (bounded) and releases it. Idempotent: a second call is a no-op.</summary>
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        try
        {
            using var stopCts = new CancellationTokenSource(StopTimeout);
            await Host.StopAsync(stopCts.Token);
        }
        catch (Exception ex) when (ex is OperationCanceledException or TimeoutException)
        {
            // A host that did not stop within the bound is released anyway; the test outcome is not masked.
            TestContext.Current.SendDiagnosticMessage("Bus stop exceeded its bound");
        }
        finally
        {
            Host.Dispose();
            Metrics.Dispose();
        }
    }
}

// ── Harness ─────────────────────────────────────────────────────────────────────

/// <summary>
/// Shared harness of the RabbitMQ delayed redelivery integration tests: unique topologies, a bus per scenario,
/// raw RabbitMQ.Client access (publish, <c>basic.get</c>, queue counters, equivalence declares, deletion) and
/// bounded, per-queue-safe cleanup. The connection string lives only in a private field and is never logged.
/// </summary>
internal sealed class RabbitMqDelayedRedeliveryHarness : IAsyncDisposable
{
    /// <summary>The AMQP header (no <c>BW-</c> prefix) carrying <see cref="DrPing.Key"/>; the ordering key source.</summary>
    internal const string OrderingKeyHeader = "dr-key";

    /// <summary>The lane count of the <c>OrderedBy</c> endpoint variant.</summary>
    internal const int OrderingLanes = 4;

    private static readonly TimeSpan CleanupTimeout = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan CountPollInterval = TimeSpan.FromMilliseconds(100);

    private readonly string _connectionString;
    private readonly object _gate = new();
    private readonly SemaphoreSlim _connectionGate = new(1, 1);
    private readonly List<DrTopology> _topologies = [];
    private IConnection? _connection;

    /// <summary>Creates a harness on the broker of <paramref name="fixture"/>.</summary>
    /// <param name="fixture">The shared Aspire fixture.</param>
    public RabbitMqDelayedRedeliveryHarness(AspireFixture fixture)
    {
        ArgumentNullException.ThrowIfNull(fixture);
        _connectionString = fixture.GetRabbitMqConnectionString();
    }

    /// <summary>
    /// Creates a unique topology and registers it for cleanup BEFORE anything touches the broker, so queues of a
    /// failed start are removed too. Defaults: <c>MaxLength(1000)</c> on the level queues, quorum source.
    /// </summary>
    /// <param name="scenario">A short scenario label used in the queue names.</param>
    /// <param name="intervals">The level intervals.</param>
    /// <returns>The registered topology.</returns>
    public DrTopology NewTopology(string scenario, params TimeSpan[] intervals) =>
        NewTopology(scenario, intervals, static t => t);

    /// <summary>
    /// Creates a unique topology, lets <paramref name="customize"/> adjust it (queue names are derived from the
    /// source name and the intervals, which <paramref name="customize"/> must keep) and registers the result.
    /// </summary>
    /// <param name="scenario">A short scenario label used in the queue names.</param>
    /// <param name="intervals">The level intervals.</param>
    /// <param name="customize">Adjusts the default topology, for example <c>t =&gt; t with { SourceDropHead = true }</c>.</param>
    /// <returns>The registered topology.</returns>
    public DrTopology NewTopology(string scenario, TimeSpan[] intervals, Func<DrTopology, DrTopology> customize)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(scenario);
        ArgumentNullException.ThrowIfNull(intervals);
        ArgumentNullException.ThrowIfNull(customize);

        string source = $"dr-{scenario}-{Guid.NewGuid():N}";
        DrTopology topology = customize(new DrTopology(source, $"{source}.dlq", intervals, LevelMaxLength: 1000));

        lock (_gate)
        {
            _topologies.Add(topology);
        }

        return topology;
    }

    /// <summary>Gets the lane an ordering key maps to on an endpoint with <see cref="OrderingLanes"/> lanes.</summary>
    /// <param name="key">The ordering key.</param>
    /// <returns>The lane index, as the runtime computes it.</returns>
    public static int LaneOf(string key) => OrderingKeyResolver.ResolveLaneIndex(key, 0, OrderingLanes);

    /// <summary>Finds a key (by a bounded loop, not a hard-coded value) that maps to a different lane than <paramref name="key"/>.</summary>
    /// <param name="key">The reference key.</param>
    /// <returns>A key on another lane.</returns>
    public static string FindKeyOnDifferentLane(string key)
    {
        int lane = LaneOf(key);
        for (int i = 0; i < 1000; i++)
        {
            string candidate = $"k{i.ToString(CultureInfo.InvariantCulture)}";
            if (LaneOf(candidate) != lane)
            {
                return candidate;
            }
        }

        throw new InvalidOperationException("No ordering key on a different lane was found.");
    }

    /// <summary>Builds and starts a bus for <paramref name="topology"/>; a start failure releases the host and rethrows.</summary>
    /// <param name="topology">The registered topology.</param>
    /// <param name="scenario">The scenario singleton the consumer reports to.</param>
    /// <param name="options">Optional knobs.</param>
    /// <param name="ct">The test token.</param>
    /// <returns>The running bus.</returns>
    public async Task<DrBus> StartBusAsync(
        DrTopology topology, DrScenario scenario, DrBusOptions? options = null, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(topology);
        ArgumentNullException.ThrowIfNull(scenario);

        options ??= new DrBusOptions();
        string connectionString = _connectionString;
        TimeSpan confirmTimeout = options.ConfirmTimeout ?? TimeSpan.FromSeconds(5);

        // An exception thrown while the host is being built propagates as is: no host exists yet to release.
        IHost host = Host.CreateDefaultBuilder()
            .ConfigureLogging(logging => logging.SetMinimumLevel(LogLevel.Warning))
            .ConfigureServices(services =>
            {
                services.AddSingleton(scenario);
                services.AddScoped<DrScenarioConsumer>();

                if (options.BusTopologyWithoutLevelQueues)
                {
                    // Registered BEFORE AddBareWireRabbitMq, whose TryAddSingleton must not replace it.
                    services.AddSingleton(new TopologyDeclaration
                    {
                        Queues =
                        [
                            new QueueDeclaration(topology.SourceQueue, Arguments: BuildSourceArguments(topology)),
                            new QueueDeclaration(topology.DeadLetterQueue, Arguments: BuildDeadLetterArguments()),
                        ],
                    });
                }

                services.AddBareWire(_ => { });
                services.AddBareWireJsonSerializer();
                services.AddBareWireObservability(o => o.EnableOpenTelemetry = false);

                services.AddBareWireRabbitMq(rmq =>
                {
                    rmq.Host(connectionString);
                    rmq.ConfigureTopology(t =>
                    {
                        t.DeclareQueue(topology.SourceQueue, durable: true, autoDelete: false, q =>
                        {
                            foreach (KeyValuePair<string, object> argument in BuildSourceArguments(topology))
                            {
                                q.Argument(argument.Key, argument.Value);
                            }
                        });

                        t.DeclareQueue(topology.DeadLetterQueue, durable: true, autoDelete: false, q =>
                        {
                            foreach (KeyValuePair<string, object> argument in BuildDeadLetterArguments())
                            {
                                q.Argument(argument.Key, argument.Value);
                            }
                        });

                        foreach (string extra in topology.ExtraQueues ?? [])
                        {
                            t.DeclareQueue(extra, durable: true, autoDelete: false);
                        }

                        if (options.DeclareDelayedRedelivery)
                        {
                            t.DeclareDelayedRedelivery(topology.SourceQueue, d =>
                            {
                                d.Intervals([.. topology.Intervals]);
                                if (topology.LevelMaxLength is { } maxLength)
                                {
                                    d.MaxLength(maxLength);
                                }

                                if (topology.LevelMaxLengthBytes is { } maxBytes)
                                {
                                    d.MaxLengthBytes(maxBytes);
                                }
                            });
                        }
                    });

                    rmq.DelayedRedeliveryConfirmTimeout(confirmTimeout);

                    rmq.ReceiveEndpoint(topology.SourceQueue, e =>
                    {
                        e.RetryCount = 0;
                        e.UseDelayedRedelivery(d => d.Intervals([.. topology.Intervals]));

                        if (options.OrderedByKey)
                        {
                            e.OrderedBy(o => o
                                .ByHeader(OrderingKeyHeader)
                                .Strategy(ConsumerOrderingStrategy.LocalPartitioned)
                                .Concurrency(OrderingLanes));
                        }

                        e.Consumer<DrScenarioConsumer, DrPing>();
                    });
                });
            })
            .Build();

        DelayedRedeliveryMetricsRecorder? metrics = null;
        try
        {
            options.ConfigureAdapter?.Invoke(
                (RabbitMqTransportAdapter)host.Services.GetRequiredService<ITransportAdapter>());

            // The listener starts before the bus: a measurement taken before Start() is never delivered.
            metrics = new DelayedRedeliveryMetricsRecorder(
                topology.SourceQueue, host.Services.GetRequiredService<IMeterFactory>());
            metrics.Start();

            await host.StartAsync(ct);
            return new DrBus(host, metrics);
        }
        catch
        {
            // A failure of the release itself must never replace the exception of the start.
            ReleaseQuietly(host, metrics);
            throw;
        }
    }

    /// <summary>
    /// Publishes <paramref name="message"/> raw (default exchange, routing key = <paramref name="queue"/>) on a
    /// channel with publisher confirms, with <c>Type = nameof(DrPing)</c> and the <c>dr-key</c> header.
    /// </summary>
    /// <param name="queue">The destination queue (the routing key).</param>
    /// <param name="message">The message; <see cref="DrPing.Id"/> becomes the AMQP <c>MessageId</c>.</param>
    /// <param name="headers">Extra AMQP headers, applied after <c>dr-key</c> (so they may override it).</param>
    /// <param name="ct">The test token.</param>
    public async Task PublishRawAsync(
        string queue, DrPing message, IDictionary<string, object?>? headers, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(queue);
        ArgumentNullException.ThrowIfNull(message);

        var amqpHeaders = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            [OrderingKeyHeader] = message.Key,
        };

        if (headers is not null)
        {
            foreach (KeyValuePair<string, object?> header in headers)
            {
                amqpHeaders[header.Key] = header.Value;
            }
        }

        var properties = new BasicProperties
        {
            MessageId = message.Id,
            Type = nameof(DrPing),
            ContentType = "application/json",
            DeliveryMode = DeliveryModes.Persistent,
            Headers = amqpHeaders,
        };

        IConnection connection = await GetConnectionAsync(ct);
        await using IChannel channel = await connection.CreateChannelAsync(
            new CreateChannelOptions(publisherConfirmationsEnabled: true, publisherConfirmationTrackingEnabled: true),
            ct);

        await channel.BasicPublishAsync(
            exchange: string.Empty,
            routingKey: queue,
            mandatory: true,
            basicProperties: properties,
            body: JsonSerializer.SerializeToUtf8Bytes(message, JsonSerializerOptions.Web),
            cancellationToken: ct);
    }

    /// <summary>Returns the number of ready messages of <paramref name="queue"/> (passive declare on a fresh channel).</summary>
    /// <exception cref="KeyNotFoundException">The queue does not exist (broker reply 404).</exception>
    public async Task<uint> MessageCountAsync(string queue, CancellationToken ct)
    {
        IConnection connection = await GetConnectionAsync(ct);

        // A passive declare of a missing queue closes the channel with 404, so every call gets its own channel.
        await using IChannel channel = await connection.CreateChannelAsync(cancellationToken: ct);
        try
        {
            QueueDeclareOk ok = await channel.QueueDeclarePassiveAsync(queue, ct);
            return ok.MessageCount;
        }
        catch (OperationInterruptedException ex) when (ex.ShutdownReason?.ReplyCode == 404)
        {
            throw new KeyNotFoundException($"Queue '{queue}' does not exist.", ex);
        }
    }

    /// <summary>
    /// Polls every 100 ms until <paramref name="queue"/> holds at least <paramref name="expected"/> messages; a
    /// missing queue counts as "not yet".
    /// </summary>
    /// <returns><see langword="true"/> when the count was reached within <paramref name="timeout"/>.</returns>
    public async Task<bool> WaitForCountAsync(string queue, uint expected, TimeSpan timeout, CancellationToken ct)
    {
        long started = Stopwatch.GetTimestamp();
        while (true)
        {
            try
            {
                if (await MessageCountAsync(queue, ct) >= expected)
                {
                    return true;
                }
            }
            catch (KeyNotFoundException)
            {
                // The queue is not there yet; keep polling until the limit.
            }

            if (Stopwatch.GetElapsedTime(started) >= timeout)
            {
                return false;
            }

            await Task.Delay(CountPollInterval, ct);
        }
    }

    /// <summary>Takes one message with <c>basic.get</c> (auto-ack), or <see langword="null"/> when the queue is empty.</summary>
    public async Task<BasicGetResult?> GetAsync(string queue, CancellationToken ct)
    {
        IConnection connection = await GetConnectionAsync(ct);
        await using IChannel channel = await connection.CreateChannelAsync(cancellationToken: ct);
        return await channel.BasicGetAsync(queue, autoAck: true, cancellationToken: ct);
    }

    /// <summary>
    /// Declares <paramref name="queue"/> (durable, non-exclusive, no auto-delete) with the given arguments; the
    /// broker answers 406 PRECONDITION_FAILED (<see cref="OperationInterruptedException"/>) when the queue exists
    /// with different arguments, so a successful call proves equivalence.
    /// </summary>
    public async Task DeclareEquivalentAsync(string queue, IDictionary<string, object?> arguments, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(arguments);

        IConnection connection = await GetConnectionAsync(ct);
        await using IChannel channel = await connection.CreateChannelAsync(cancellationToken: ct);
        await channel.QueueDeclareAsync(
            queue, durable: true, exclusive: false, autoDelete: false, arguments: arguments, cancellationToken: ct);
    }

    /// <summary>Deletes <paramref name="queue"/>; deleting a missing queue is a no-op.</summary>
    public async Task DeleteQueueAsync(string queue, CancellationToken ct)
    {
        IConnection connection = await GetConnectionAsync(ct);
        await using IChannel channel = await connection.CreateChannelAsync(cancellationToken: ct);
        await channel.QueueDeleteAsync(queue, ifUnused: false, ifEmpty: false, cancellationToken: ct);
    }

    /// <summary>Reads an AMQP header as text (<c>byte[]</c> values are UTF-8 decoded), or null when absent.</summary>
    /// <param name="properties">The properties of a received message.</param>
    /// <param name="name">The header name.</param>
    public static string? ReadHeader(IReadOnlyBasicProperties properties, string name)
    {
        ArgumentNullException.ThrowIfNull(properties);

        if (properties.Headers is null || !properties.Headers.TryGetValue(name, out object? value))
        {
            return null;
        }

        return value switch
        {
            null => null,
            byte[] bytes => System.Text.Encoding.UTF8.GetString(bytes),
            string text => text,
            _ => Convert.ToString(value, CultureInfo.InvariantCulture),
        };
    }

    /// <summary>Deletes the queues of every registered topology (bounded, per queue) and closes the connection.</summary>
    public async ValueTask DisposeAsync()
    {
        DrTopology[] topologies;
        lock (_gate)
        {
            topologies = [.. _topologies];
        }

        // Own bounded token: the test token may already be cancelled (that is when cleanup matters most).
        using var cleanupCts = new CancellationTokenSource(CleanupTimeout);
        try
        {
            foreach (DrTopology topology in topologies)
            {
                foreach (string queue in QueuesOf(topology))
                {
                    try
                    {
                        await DeleteQueueAsync(queue, cleanupCts.Token);
                    }
                    catch (OperationCanceledException) when (cleanupCts.IsCancellationRequested)
                    {
                        TestContext.Current.SendDiagnosticMessage("Broker cleanup exceeded its bound");
                        return;
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        TestContext.Current.SendDiagnosticMessage(
                            $"Cleanup of queue '{queue}' failed: {ex.GetType().Name}");
                    }
                }
            }
        }
        finally
        {
            await CloseConnectionAsync(cleanupCts.Token);
            _connectionGate.Dispose();
        }
    }

    private static IEnumerable<string> QueuesOf(DrTopology topology)
    {
        yield return topology.SourceQueue;
        yield return topology.DeadLetterQueue;

        foreach (string level in topology.LevelQueues)
        {
            yield return level;
        }

        foreach (string extra in topology.ExtraQueues ?? [])
        {
            yield return extra;
        }
    }

    private static Dictionary<string, object> BuildSourceArguments(DrTopology topology)
    {
        // The empty dead-letter exchange (the default exchange) is set as a raw argument: the typed
        // DeadLetterExchange("") configurator rejects an empty name.
        var arguments = new Dictionary<string, object>
        {
            ["x-queue-type"] = "quorum",
            ["x-dead-letter-exchange"] = string.Empty,
            ["x-dead-letter-routing-key"] = topology.DeadLetterQueue,
        };

        if (topology.SourceDropHead)
        {
            arguments["x-max-length"] = 100L;
            arguments["x-overflow"] = "drop-head";
        }

        return arguments;
    }

    private static Dictionary<string, object> BuildDeadLetterArguments() =>
        new() { ["x-queue-type"] = "quorum" };

    private static void ReleaseQuietly(IHost host, DelayedRedeliveryMetricsRecorder? metrics)
    {
        try
        {
            metrics?.Dispose();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            TestContext.Current.SendDiagnosticMessage($"Metrics release failed: {ex.GetType().Name}");
        }

        try
        {
            host.Dispose();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            TestContext.Current.SendDiagnosticMessage($"Host release failed: {ex.GetType().Name}");
        }
    }

    private async Task<IConnection> GetConnectionAsync(CancellationToken ct)
    {
        if (_connection is { IsOpen: true } open)
        {
            return open;
        }

        await _connectionGate.WaitAsync(ct);
        try
        {
            if (_connection is not { IsOpen: true })
            {
                var factory = new ConnectionFactory
                {
                    Uri = new Uri(_connectionString),
                    AutomaticRecoveryEnabled = false,
                };

                _connection = await factory.CreateConnectionAsync(ct);
            }

            return _connection;
        }
        finally
        {
            _connectionGate.Release();
        }
    }

    private async Task CloseConnectionAsync(CancellationToken ct)
    {
        IConnection? connection = _connection;
        if (connection is null)
        {
            return;
        }

        try
        {
            await connection.CloseAsync(ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            TestContext.Current.SendDiagnosticMessage($"Connection close failed: {ex.GetType().Name}");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            TestContext.Current.SendDiagnosticMessage("Connection close exceeded its bound");
        }
        finally
        {
            connection.Dispose();
        }
    }
}

// ── Channel decorator ───────────────────────────────────────────────────────────

/// <summary>
/// Decorator of <see cref="IChannel"/> built on <see cref="DispatchProxy"/>: forwards every call to the real channel;
/// for the first N <c>BasicPublishAsync</c> calls it waits for the real publish to complete (so the broker holds the
/// copy) and then withholds the result until the supplied token is cancelled, which the adapter observes as a
/// confirm timeout.
/// </summary>
// DispatchProxy.Create needs a non-sealed proxy type; sealing breaks it at runtime.
#pragma warning disable CA1852
internal class ConfirmWithholdingChannel : DispatchProxy
#pragma warning restore CA1852
{
    private IChannel? _inner;
    private int _remainingWithheld;

    /// <summary>Wraps <paramref name="inner"/>; the first <paramref name="withheldPublishes"/> publishes are withheld.</summary>
    /// <param name="inner">The real channel.</param>
    /// <param name="withheldPublishes">How many publishes have their result withheld.</param>
    /// <returns>The decorated channel.</returns>
    public static IChannel Wrap(IChannel inner, int withheldPublishes)
    {
        ArgumentNullException.ThrowIfNull(inner);

        IChannel proxy = Create<IChannel, ConfirmWithholdingChannel>();
        var decorator = (ConfirmWithholdingChannel)(object)proxy;
        decorator._inner = inner;
        decorator._remainingWithheld = withheldPublishes;
        return proxy;
    }

    /// <inheritdoc />
    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
    {
        ArgumentNullException.ThrowIfNull(targetMethod);

        object? result;
        try
        {
            result = targetMethod.Invoke(_inner, args);
        }
        catch (TargetInvocationException ex) when (ex.InnerException is not null)
        {
            // The real exception (for example AlreadyClosedException) must reach the adapter unwrapped.
            ExceptionDispatchInfo.Capture(ex.InnerException).Throw();
            throw;
        }

        if (targetMethod.Name == nameof(IChannel.BasicPublishAsync)
            && result is ValueTask real
            && args is { Length: > 0 } && args[^1] is CancellationToken token
            && TryTakeWithheld())
        {
            return new ValueTask(WithholdAsync(real, token));
        }

        return result;
    }

    private bool TryTakeWithheld()
    {
        while (true)
        {
            int current = Volatile.Read(ref _remainingWithheld);
            if (current <= 0)
            {
                return false;
            }

            if (Interlocked.CompareExchange(ref _remainingWithheld, current - 1, current) == current)
            {
                return true;
            }
        }
    }

    private static async Task WithholdAsync(ValueTask real, CancellationToken token)
    {
        await real;
        await Task.Delay(Timeout.Infinite, token);
    }
}
