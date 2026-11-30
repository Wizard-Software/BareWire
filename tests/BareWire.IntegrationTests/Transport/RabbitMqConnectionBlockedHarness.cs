using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using BareWire.Abstractions;
using BareWire.Abstractions.Topology;
using BareWire.Abstractions.Transport;
using BareWire.Serialization.Json;
using BareWire.Transport.RabbitMQ;
using BareWire.Transport.RabbitMQ.Topology;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using RabbitMQ.Client;
using Xunit;
using ExchangeType = BareWire.Abstractions.ExchangeType;

namespace BareWire.IntegrationTests.Transport;

// ── Collection ──────────────────────────────────────────────────────────────────

/// <summary>
/// xUnit collection that gives the connection-blocked tests their OWN <see cref="AspireFixture"/> (own AppHost, own
/// broker container) and runs them without parallelization, so a broker-wide memory alarm never touches another
/// collection. Not named "...Collection" (CA1711).
/// </summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class RabbitMqConnectionBlockedIsolation : ICollectionFixture<AspireFixture>
{
    /// <summary>The collection name every connection-blocked test class opts into via <c>[Collection(Name)]</c>.</summary>
    public const string Name = "RabbitMqConnectionBlocked";
}

// ── Messages ────────────────────────────────────────────────────────────────────

/// <summary>The message the scenarios publish raw to the endpoint queue.</summary>
/// <param name="Id">Identifies the message; the AMQP <c>MessageId</c> of the publication.</param>
public sealed record CbPing(string Id);

/// <summary>An event the bus publishes directly (not from a consumer).</summary>
/// <param name="Id">Identifies the event.</param>
public sealed record CbSideEvent(string Id);

/// <summary>An event a consumer publishes through the bus while handling a <see cref="CbPing"/>.</summary>
/// <param name="Id">Identifies the event.</param>
public sealed record CbEcho(string Id);

/// <summary>The failure the failing scenario consumer throws on purpose.</summary>
/// <param name="message">The failure description.</param>
public sealed class CbSimulatedFailureException(string message) : Exception(message);

/// <summary>One recorded delivery of the failing-consumer scenario.</summary>
/// <param name="Id">The <see cref="CbPing.Id"/> of the delivered message.</param>
/// <param name="Redelivered">Whether the broker flagged the delivery as redelivered (<c>BW-Redelivered</c>).</param>
/// <param name="DelayedRedeliveryCount">The <c>BW-DelayedRedeliveryCount</c> header, or null when absent.</param>
/// <param name="At">Wall-clock time of the delivery.</param>
public sealed record CbDelivery(string Id, bool Redelivered, int? DelayedRedeliveryCount, DateTimeOffset At);

// ── Scenario ────────────────────────────────────────────────────────────────────

/// <summary>
/// Thread-safe recorder and gate shared (as a DI singleton) by the scenario consumers. Every counter is read from a
/// snapshot, so the polling waits never observe a torn state.
/// </summary>
public sealed class CbScenario
{
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(50);
    private static readonly TimeSpan GateBound = TimeSpan.FromSeconds(60);

    private readonly object _gate = new();
    private readonly TaskCompletionSource _gateOpen = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly List<CbDelivery> _deliveries = [];
    private int _entered;
    private int _handled;
    private int _publishStarted;
    private int _publishReturned;
    private int _succeed;

    /// <summary>Opens the gate every scenario consumer waits on before doing any work.</summary>
    public void OpenGate() => _gateOpen.TrySetResult();

    /// <summary>Waits, bounded by 60 s, until the gate is open.</summary>
    /// <param name="ct">The consume token.</param>
    public Task WaitGateAsync(CancellationToken ct) => _gateOpen.Task.WaitAsync(GateBound, ct);

    /// <summary>Gets or sets the switch of the failing consumer: when set it stops throwing.</summary>
    public bool Succeed
    {
        get => Volatile.Read(ref _succeed) == 1;
        set => Volatile.Write(ref _succeed, value ? 1 : 0);
    }

    /// <summary>Records that a handler passed the gate.</summary>
    public void RecordEntered(string id) => Interlocked.Increment(ref _entered);

    /// <summary>Records that a handler is about to call <c>PublishAsync</c>.</summary>
    public void RecordPublishStarted(string id) => Interlocked.Increment(ref _publishStarted);

    /// <summary>Records that <c>PublishAsync</c> returned to a handler.</summary>
    public void RecordPublishReturned(string id) => Interlocked.Increment(ref _publishReturned);

    /// <summary>Records that a handler completed.</summary>
    public void RecordHandled(string id) => Interlocked.Increment(ref _handled);

    /// <summary>Records one delivery of the failing consumer with its broker-stamped headers.</summary>
    public void RecordDelivery(string id, IReadOnlyDictionary<string, string> headers)
    {
        ArgumentNullException.ThrowIfNull(headers);

        bool redelivered = headers.TryGetValue("BW-Redelivered", out string? flag)
            && string.Equals(flag, "true", StringComparison.Ordinal);
        int? count = headers.TryGetValue(DelayedRedeliveryHeaders.Count, out string? raw)
            && int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed)
                ? parsed
                : null;

        lock (_gate)
        {
            _deliveries.Add(new CbDelivery(id, redelivered, count, DateTimeOffset.UtcNow));
        }
    }

    /// <summary>Gets the number of handlers that passed the gate.</summary>
    public int EnteredCount => Volatile.Read(ref _entered);

    /// <summary>Gets the number of handlers that completed.</summary>
    public int HandledCount => Volatile.Read(ref _handled);

    /// <summary>Gets the number of <c>PublishAsync</c> calls that started and have not returned yet.</summary>
    public int PublishPendingCount => Volatile.Read(ref _publishStarted) - Volatile.Read(ref _publishReturned);

    /// <summary>Gets the number of <c>PublishAsync</c> calls that returned to a handler.</summary>
    public int PublishReturnedCount => Volatile.Read(ref _publishReturned);

    /// <summary>Gets a snapshot of the deliveries of <paramref name="id"/>, in arrival order.</summary>
    public IReadOnlyList<CbDelivery> Deliveries(string id)
    {
        lock (_gate)
        {
            return [.. _deliveries.Where(d => string.Equals(d.Id, id, StringComparison.Ordinal))];
        }
    }

    /// <summary>Gets a snapshot of every delivery in arrival order.</summary>
    public IReadOnlyList<CbDelivery> AllDeliveries
    {
        get
        {
            lock (_gate)
            {
                return [.. _deliveries];
            }
        }
    }

    /// <summary>Polls <paramref name="condition"/> until it holds or <paramref name="timeout"/> elapses.</summary>
    /// <returns><see langword="true"/> when the condition held within the limit.</returns>
    public async Task<bool> WaitForAsync(Func<CbScenario, bool> condition, TimeSpan timeout, CancellationToken ct)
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
}

// ── Consumers ───────────────────────────────────────────────────────────────────

/// <summary>Waits for the gate, then records the message as handled.</summary>
internal sealed class CbGatedConsumer(CbScenario scenario) : IConsumer<CbPing>
{
    /// <inheritdoc />
    public async Task ConsumeAsync(ConsumeContext<CbPing> context)
    {
        ArgumentNullException.ThrowIfNull(context);

        await scenario.WaitGateAsync(context.CancellationToken);
        scenario.RecordHandled(context.Message.Id);
    }
}

/// <summary>Waits for the gate, then publishes a <see cref="CbEcho"/> through the bus and records every step.</summary>
internal sealed class CbRepublishingConsumer(CbScenario scenario) : IConsumer<CbPing>
{
    /// <inheritdoc />
    public async Task ConsumeAsync(ConsumeContext<CbPing> context)
    {
        ArgumentNullException.ThrowIfNull(context);

        await scenario.WaitGateAsync(context.CancellationToken);
        string id = context.Message.Id;
        scenario.RecordEntered(id);
        scenario.RecordPublishStarted(id);
        await context.PublishAsync(new CbEcho(id), context.CancellationToken);
        scenario.RecordPublishReturned(id);
        scenario.RecordHandled(id);
    }
}

/// <summary>Waits for the gate, records every delivery and throws until <see cref="CbScenario.Succeed"/> is set.</summary>
internal sealed class CbFailingConsumer(CbScenario scenario) : IConsumer<CbPing>
{
    /// <inheritdoc />
    public async Task ConsumeAsync(ConsumeContext<CbPing> context)
    {
        ArgumentNullException.ThrowIfNull(context);

        await scenario.WaitGateAsync(context.CancellationToken);
        scenario.RecordDelivery(context.Message.Id, context.Headers);

        if (!scenario.Succeed)
        {
            throw new CbSimulatedFailureException("Scenario failure (test)");
        }

        scenario.RecordHandled(context.Message.Id);
    }
}

// ── Log capture ─────────────────────────────────────────────────────────────────

/// <summary>One captured log entry.</summary>
/// <param name="Category">The logger category.</param>
/// <param name="Level">The level.</param>
/// <param name="Message">The formatted message.</param>
/// <param name="ExceptionType">The exception type name, or null.</param>
/// <param name="At">When the entry was written.</param>
internal sealed record CbLogEntry(
    string Category, LogLevel Level, string Message, string? ExceptionType, DateTimeOffset At);

/// <summary>Captures bus log entries for assertions. Thread-safe: entries live in a concurrent queue.</summary>
internal sealed class CbLogCapture : ILoggerProvider
{
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(100);

    private readonly ConcurrentQueue<CbLogEntry> _entries = new();

    /// <summary>Gets a snapshot of the entries captured so far, in arrival order.</summary>
    public IReadOnlyList<CbLogEntry> Entries => [.. _entries];

    /// <summary>Polls a snapshot of the entries until one matches or <paramref name="timeout"/> elapses.</summary>
    /// <returns><see langword="true"/> when an entry matched within the limit.</returns>
    public async Task<bool> WaitForAsync(Func<CbLogEntry, bool> match, TimeSpan timeout, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(match);

        long started = Stopwatch.GetTimestamp();
        while (true)
        {
            if (Entries.Any(match))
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

    /// <inheritdoc />
    public ILogger CreateLogger(string categoryName) => new CaptureLogger(categoryName, _entries);

    /// <inheritdoc />
    public void Dispose()
    {
        // Nothing to release: the captured entries stay readable after the host is gone.
    }

    private sealed class CaptureLogger(string category, ConcurrentQueue<CbLogEntry> entries) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel != LogLevel.None;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            entries.Enqueue(new CbLogEntry(
                category, logLevel, formatter(state, exception), exception?.GetType().Name, DateTimeOffset.UtcNow));
        }
    }
}

// ── Docker ──────────────────────────────────────────────────────────────────────

/// <summary>Runs the <c>docker</c> CLI without a shell, with a hard timeout and process-tree kill.</summary>
internal static class CbDocker
{
    /// <summary>The default bound of one docker call.</summary>
    internal static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Runs <c>docker</c> with <paramref name="args"/> (each one element of the argument list) and returns stdout.
    /// </summary>
    /// <param name="args">The arguments.</param>
    /// <param name="timeout">The bound of the call; exceeding it throws <see cref="TimeoutException"/>.</param>
    /// <param name="ct">The caller token; cancelling it surfaces as <see cref="OperationCanceledException"/>.</param>
    /// <exception cref="Win32Exception">The docker CLI is not installed.</exception>
    /// <exception cref="InvalidOperationException">docker exited with a non-zero code.</exception>
    public static async Task<string> RunAsync(IReadOnlyList<string> args, TimeSpan timeout, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(args);

        var startInfo = new ProcessStartInfo("docker")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };

        foreach (string arg in args)
        {
            startInfo.ArgumentList.Add(arg);
        }

        using var process = new Process { StartInfo = startInfo };
        process.Start();

        Task<string> stdout = process.StandardOutput.ReadToEndAsync(CancellationToken.None);
        Task<string> stderr = process.StandardError.ReadToEndAsync(CancellationToken.None);

        using var timeoutCts = new CancellationTokenSource(timeout);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, timeoutCts.Token);
        try
        {
            await process.WaitForExitAsync(linked.Token);
        }
        catch (OperationCanceledException)
        {
            KillQuietly(process);
            try
            {
                // Let the readers observe the closed pipes before the process is disposed.
                await Task.WhenAll(stdout, stderr).WaitAsync(TimeSpan.FromSeconds(2), CancellationToken.None);
            }
            catch (Exception ex) when (ex is TimeoutException or IOException or InvalidOperationException
                or ObjectDisposedException)
            {
                // The process was killed; its output is discarded either way.
            }

            if (ct.IsCancellationRequested)
            {
                throw;
            }

            throw new TimeoutException(
                $"docker '{(args.Count > 0 ? args[0] : string.Empty)}' exceeded {timeout.TotalSeconds:F0} s");
        }

        string output = await stdout;
        string error = await stderr;
        if (process.ExitCode != 0)
        {
            string head = error.Length > 500 ? error[..500] : error;
            throw new InvalidOperationException($"docker exited with code {process.ExitCode}: {head}");
        }

        return output;
    }

    private static void KillQuietly(Process process)
    {
        try
        {
            process.Kill(entireProcessTree: true);
        }
        catch (InvalidOperationException)
        {
            // The process already exited.
        }
    }
}

// ── Broker alarm ────────────────────────────────────────────────────────────────

/// <summary>One row of <c>rabbitmqctl list_connections</c>.</summary>
/// <param name="Name">The client-provided connection name.</param>
/// <param name="State">The connection state (<c>running</c>, <c>blocking</c>, <c>blocked</c>, <c>closing</c>, ...).</param>
internal sealed record CbConnectionState(string Name, string State);

/// <summary>
/// Enables and disables a broker memory alarm on the RabbitMQ container this collection's Aspire fixture started.
/// The container is identified by the resource-name prefix <c>rmq-</c> and cross-checked against the broker's
/// <c>cluster_name</c> before anything that changes state runs; when exactly one container does not match, the test
/// is skipped. The alarm is always reset on disposal when it was armed.
/// </summary>
internal sealed class BrokerMemoryAlarm : IAsyncDisposable
{
    private const string FallbackWatermark = "0.6";
    private const string ContainerNamePrefix = "rmq-";

    private static readonly TimeSpan ProbeBlockWindow = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan UnblockWindow = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan ResetWindow = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan CloseWindow = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan TriggerInterval = TimeSpan.FromMilliseconds(250);

    private static readonly Regex NumericToken = new(
        @"^[0-9]+(\.[0-9]+)?$", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    private static readonly Regex ClusterNameEval = new(
        "^<<\"(.+)\">>$", RegexOptions.CultureInvariant | RegexOptions.Singleline);

    private static readonly Regex ConnectionNameProperty = new(
        "\\{\"connection_name\",\"([^\"]*)\"\\}", RegexOptions.CultureInvariant);

    private static readonly Regex VersionPlain = new(
        @"RabbitMQ version:\s*([0-9]+\.[0-9]+\.[0-9]+)", RegexOptions.CultureInvariant);

    private static readonly Regex VersionTuple = new(
        "\\{rabbit,\\s*\"[^\"]*\",\\s*\"([0-9]+\\.[0-9]+\\.[0-9]+)\"\\}", RegexOptions.CultureInvariant);

    private readonly string _containerId;
    private readonly IConnection _probe;
    private readonly IChannel _probeChannel;
    private readonly string _probeQueue;
    private readonly ITestOutputHelper _output;

    private TaskCompletionSource? _blockedSignal;
    private TaskCompletionSource? _unblockedSignal;
    private int _blockedFlag;
    private int _armed;
    private int _disposed;
    private string _restoreToken = FallbackWatermark;

    private BrokerMemoryAlarm(
        string containerId, IConnection probe, IChannel probeChannel, string probeQueue, ITestOutputHelper output)
    {
        _containerId = containerId;
        _probe = probe;
        _probeChannel = probeChannel;
        _probeQueue = probeQueue;
        _output = output;

        _probe.ConnectionBlockedAsync += (_, _) =>
        {
            Volatile.Write(ref _blockedFlag, 1);
            Volatile.Read(ref _blockedSignal)?.TrySetResult();
            return Task.CompletedTask;
        };

        _probe.ConnectionUnblockedAsync += (_, _) =>
        {
            Volatile.Write(ref _blockedFlag, 0);
            Volatile.Read(ref _unblockedSignal)?.TrySetResult();
            return Task.CompletedTask;
        };
    }

    /// <summary>Gets whether the probe connection is currently blocked by the broker.</summary>
    public bool IsBlocked => Volatile.Read(ref _blockedFlag) == 1;

    /// <summary>
    /// Opens the probe connection, identifies the broker container (skipping the test when it cannot be identified
    /// unambiguously) and verifies <c>rabbitmqctl</c> works in it.
    /// </summary>
    /// <param name="connectionString">The Aspire connection string of the broker (never written to any output).</param>
    /// <param name="output">The test output.</param>
    /// <param name="ct">The test token.</param>
    public static async Task<BrokerMemoryAlarm> CreateAsync(
        string connectionString, ITestOutputHelper output, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        ArgumentNullException.ThrowIfNull(output);

        try
        {
            await CbDocker.RunAsync(["version", "--format", "{{.Server.Version}}"], CbDocker.DefaultTimeout, ct);
        }
        catch (Win32Exception)
        {
            Assert.Skip("The docker CLI is not available, so the broker alarm cannot be controlled.");
        }
        catch (InvalidOperationException)
        {
            Assert.Skip("The docker daemon is not reachable, so the broker alarm cannot be controlled.");
        }

        var factory = new ConnectionFactory
        {
            Uri = new Uri(connectionString),
            AutomaticRecoveryEnabled = false,
            ClientProvidedName = "cb-probe",
        };

        IConnection probe = await factory.CreateConnectionAsync(ct);
        try
        {
            string containerId = await IdentifyContainerAsync(probe, ct);

            string status = await CbDocker.RunAsync(Exec(containerId, "rabbitmqctl", "-q", "status"), CbDocker.DefaultTimeout, ct);
            output.WriteLine($"Broker version: {ExtractVersion(status)}");

            IChannel channel = await probe.CreateChannelAsync(cancellationToken: ct);
            string queue = $"cb-probe-{Guid.NewGuid():N}";
            await channel.QueueDeclareAsync(
                queue, durable: false, exclusive: true, autoDelete: true, arguments: null, cancellationToken: ct);

            return new BrokerMemoryAlarm(containerId, probe, channel, queue, output);
        }
        catch
        {
            using var closeCts = new CancellationTokenSource(CloseWindow);
            await CloseQuietlyAsync(probe, closeCts.Token);
            throw;
        }
    }

    /// <summary>Publishes <paramref name="message"/> raw to <paramref name="queue"/> on a confirmed channel (before the alarm).</summary>
    public async Task PublishRawAsync(string queue, CbPing message, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(queue);
        ArgumentNullException.ThrowIfNull(message);

        var properties = new BasicProperties
        {
            MessageId = message.Id,
            Type = nameof(CbPing),
            ContentType = "application/json",
            DeliveryMode = DeliveryModes.Persistent,
        };

        using var window = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, window.Token);
        await using IChannel channel = await _probe.CreateChannelAsync(
            new CreateChannelOptions(publisherConfirmationsEnabled: true, publisherConfirmationTrackingEnabled: true),
            linked.Token);

        await channel.BasicPublishAsync(
            exchange: string.Empty,
            routingKey: queue,
            mandatory: true,
            basicProperties: properties,
            body: JsonSerializer.SerializeToUtf8Bytes(message, JsonSerializerOptions.Web),
            cancellationToken: linked.Token);
    }

    /// <summary>
    /// Raises the memory alarm (watermark 0) and publishes unconfirmed trigger messages from the probe until the
    /// broker blocks the probe connection (<c>ConnectionBlockedAsync</c>) or 20 s pass.
    /// </summary>
    public async Task EnableAsync(CancellationToken ct)
    {
        string token = await ReadWatermarkTokenAsync(ct);
        _restoreToken = token;

        // Armed BEFORE the state-changing command: any failure from here on still gets the reset on disposal.
        Volatile.Write(ref _armed, 1);

        var blocked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Volatile.Write(ref _blockedSignal, blocked);

        await CbDocker.RunAsync(
            Exec(_containerId, "rabbitmqctl", "set_vm_memory_high_watermark", "0"), CbDocker.DefaultTimeout, ct);

        long started = Stopwatch.GetTimestamp();
        while (!blocked.Task.IsCompleted)
        {
            if (Stopwatch.GetElapsedTime(started) >= ProbeBlockWindow)
            {
                throw new InvalidOperationException(
                    "The broker did not block the probe connection within 20 s of raising the memory alarm.");
            }

            await _probeChannel.BasicPublishAsync(
                exchange: string.Empty,
                routingKey: _probeQueue,
                mandatory: false,
                basicProperties: new BasicProperties(),
                body: new byte[] { 0 },
                cancellationToken: ct);

            await Task.WhenAny(blocked.Task, Task.Delay(TriggerInterval, ct));
        }
    }

    /// <summary>Restores the watermark and waits (30 s) until the probe connection is unblocked.</summary>
    public async Task DisableAsync(CancellationToken ct)
    {
        TaskCompletionSource unblocked = ArmUnblockedSignal();
        await ResetWatermarkAsync(ct);

        if (IsBlocked)
        {
            await unblocked.Task.WaitAsync(UnblockWindow, ct);
        }
    }

    /// <summary>
    /// Lists the broker connections (<c>rabbitmqctl list_connections</c>). A list, not a map: after earlier tests the
    /// same client name can appear again in a <c>closing</c> state.
    /// </summary>
    /// <param name="ct">The token.</param>
    /// <param name="timeout">The bound of the docker call; defaults to 30 s.</param>
    public async Task<IReadOnlyList<CbConnectionState>> ConnectionStatesAsync(
        CancellationToken ct, TimeSpan? timeout = null)
    {
        string output = await CbDocker.RunAsync(
            Exec(_containerId, "rabbitmqctl", "-q", "list_connections", "--no-table-headers", "client_properties", "state"),
            timeout ?? CbDocker.DefaultTimeout,
            ct);

        // One row per line: the client properties term, a tab, the state. user_provided_name is not an info item on
        // this broker version, so the client-provided name is read from the "connection_name" property.
        var rows = new List<CbConnectionState>();
        foreach (string line in output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            int tab = line.LastIndexOf('\t');
            if (tab < 0)
            {
                continue;
            }

            Match name = ConnectionNameProperty.Match(line[..tab]);
            if (name.Success)
            {
                rows.Add(new CbConnectionState(name.Groups[1].Value, line[(tab + 1)..].Trim()));
            }
        }

        return rows;
    }

    /// <summary>
    /// Polls the connection list until exactly one active (not <c>closing</c>/<c>closed</c>) connection named
    /// <paramref name="name"/> satisfies <paramref name="predicate"/>, within the hard window <paramref name="window"/>.
    /// </summary>
    /// <returns>Whether the predicate held, and the last observed state of the connection (null when none).</returns>
    public async Task<(bool Matched, string? LastState)> WaitForStateAsync(
        string name, Func<string, bool> predicate, TimeSpan window, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(predicate);

        long started = Stopwatch.GetTimestamp();
        string? last = null;
        while (true)
        {
            TimeSpan remaining = window - Stopwatch.GetElapsedTime(started);
            if (remaining <= TimeSpan.Zero)
            {
                return (false, last);
            }

            try
            {
                IReadOnlyList<CbConnectionState> rows = await ConnectionStatesAsync(
                    ct, remaining < CbDocker.DefaultTimeout ? remaining : CbDocker.DefaultTimeout);
                CbConnectionState[] active =
                [
                    .. rows.Where(r => string.Equals(r.Name, name, StringComparison.Ordinal)
                        && !string.Equals(r.State, "closing", StringComparison.Ordinal)
                        && !string.Equals(r.State, "closed", StringComparison.Ordinal)),
                ];

                if (active.Length == 1)
                {
                    last = active[0].State;
                    if (predicate(last))
                    {
                        return (true, last);
                    }
                }
                else
                {
                    last = $"<{active.Length} active entries>";
                }
            }
            catch (TimeoutException)
            {
                // The window is a hard limit: the loop re-evaluates the remaining time and ends.
            }

            await Task.Delay(TimeSpan.FromMilliseconds(250), ct);
        }
    }

    /// <summary>Resets the alarm when armed (own 30 s budgets for the reset and for the unblock wait), then closes the probe.</summary>
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        if (Volatile.Read(ref _armed) == 1)
        {
            TaskCompletionSource unblocked = ArmUnblockedSignal();

            using var resetCts = new CancellationTokenSource(ResetWindow);
            try
            {
                await ResetWatermarkAsync(resetCts.Token);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || resetCts.IsCancellationRequested)
            {
                _output.WriteLine($"Alarm reset failed: {ex.GetType().Name}");
            }

            if (IsBlocked)
            {
                using var unblockCts = new CancellationTokenSource(UnblockWindow);
                try
                {
                    await unblocked.Task.WaitAsync(unblockCts.Token);
                }
                catch (Exception ex) when (ex is not OperationCanceledException || unblockCts.IsCancellationRequested)
                {
                    _output.WriteLine($"Alarm unblock wait failed: {ex.GetType().Name}");
                }
            }
        }

        using var closeCts = new CancellationTokenSource(CloseWindow);
        try
        {
            await _probe.CloseAsync(closeCts.Token);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || closeCts.IsCancellationRequested)
        {
            _output.WriteLine($"Probe close failed: {ex.GetType().Name}");
        }
        finally
        {
            _probe.Dispose();
        }
    }

    private TaskCompletionSource ArmUnblockedSignal()
    {
        var unblocked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Volatile.Write(ref _unblockedSignal, unblocked);
        return unblocked;
    }

    private async Task ResetWatermarkAsync(CancellationToken ct)
    {
        await CbDocker.RunAsync(
            Exec(_containerId, "rabbitmqctl", "set_vm_memory_high_watermark", _restoreToken),
            CbDocker.DefaultTimeout,
            ct);
        Volatile.Write(ref _armed, 0);
    }

    private async Task<string> ReadWatermarkTokenAsync(CancellationToken ct)
    {
        string raw = (await CbDocker.RunAsync(
            Exec(_containerId, "rabbitmqctl", "-q", "eval", "vm_memory_monitor:get_vm_memory_high_watermark()."),
            CbDocker.DefaultTimeout,
            ct)).Trim();

        // Never saved: a non-numeric value, or a value that is zero or negative (it would restore the alarm itself).
        if (NumericToken.IsMatch(raw)
            && double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out double parsed)
            && parsed > 0)
        {
            return raw;
        }

        _output.WriteLine(
            $"Memory watermark read from the broker was not a positive plain number; the restore value is {FallbackWatermark}.");
        return FallbackWatermark;
    }

    private static async Task<string> IdentifyContainerAsync(IConnection probe, CancellationToken ct)
    {
        if (probe.ServerProperties is not { } serverProperties
            || !serverProperties.TryGetValue("cluster_name", out object? rawName)
            || rawName is not byte[] nameBytes)
        {
            Assert.Skip("The broker did not report a cluster_name, so its container cannot be identified.");
            return string.Empty;
        }

        string clusterName = Encoding.UTF8.GetString(nameBytes);
        int at = clusterName.LastIndexOf('@');
        string hostPart = at >= 0 ? clusterName[(at + 1)..] : clusterName;

        string listing = await CbDocker.RunAsync(
            ["ps", "--no-trunc", "--filter", "status=running", "--filter", "name=" + ContainerNamePrefix,
                "--format", "{{.ID}}\t{{.Names}}"],
            CbDocker.DefaultTimeout,
            ct);

        var candidates = new List<string>();
        foreach (string line in listing.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            string[] cells = line.Split('\t');
            if (cells.Length < 2
                || !Regex.IsMatch(cells[0], "^[0-9a-f]{64}$", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking))
            {
                continue;
            }

            if (cells[1].Split(',').Any(n => n.StartsWith(ContainerNamePrefix, StringComparison.Ordinal)))
            {
                candidates.Add(cells[0]);
            }
        }

        // Narrow by the container hostname BEFORE any exec: no command ever runs in a container of another broker.
        var matches = new List<string>();
        foreach (string id in candidates)
        {
            string hostname = (await CbDocker.RunAsync(
                ["inspect", "--format", "{{.Config.Hostname}}", id], CbDocker.DefaultTimeout, ct)).Trim();
            if (string.Equals(hostname, hostPart, StringComparison.Ordinal))
            {
                matches.Add(id);
            }
        }

        if (matches.Count != 1)
        {
            Assert.Skip(
                $"Expected exactly one RabbitMQ container matching the broker ({candidates.Count} candidate(s), "
                + $"{matches.Count} match(es)); the alarm is not raised on an uncertain container.");
        }

        string evaluated = (await CbDocker.RunAsync(
            Exec(matches[0], "rabbitmqctl", "-q", "eval", "rabbit_nodes:cluster_name()."),
            CbDocker.DefaultTimeout,
            ct)).Trim();

        Match m = ClusterNameEval.Match(evaluated);
        if (!m.Success || !string.Equals(m.Groups[1].Value, clusterName, StringComparison.Ordinal))
        {
            Assert.Skip("The cluster name reported inside the candidate container does not match the broker.");
        }

        return matches[0];
    }

    private static string ExtractVersion(string status)
    {
        Match plain = VersionPlain.Match(status);
        if (plain.Success)
        {
            return plain.Groups[1].Value;
        }

        Match tuple = VersionTuple.Match(status);
        return tuple.Success ? tuple.Groups[1].Value : "unknown";
    }

    private static List<string> Exec(string containerId, params string[] command) =>
        ["exec", containerId, .. command];

    private static async Task CloseQuietlyAsync(IConnection connection, CancellationToken ct)
    {
        try
        {
            await connection.CloseAsync(ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || ct.IsCancellationRequested)
        {
            TestContext.Current.SendDiagnosticMessage($"Probe close failed: {ex.GetType().Name}");
        }
        finally
        {
            connection.Dispose();
        }
    }
}

// ── Inspector ───────────────────────────────────────────────────────────────────

/// <summary>Queue inspection over one connection that never publishes, so the broker never blocks it.</summary>
internal sealed class CbInspector : IAsyncDisposable
{
    private static readonly TimeSpan CloseWindow = TimeSpan.FromSeconds(10);

    private readonly IConnection _connection;

    private CbInspector(IConnection connection) => _connection = connection;

    /// <summary>Opens the inspection connection (<c>cb-inspect</c>).</summary>
    public static async Task<CbInspector> CreateAsync(string connectionString, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);

        var factory = new ConnectionFactory
        {
            Uri = new Uri(connectionString),
            AutomaticRecoveryEnabled = false,
            ClientProvidedName = "cb-inspect",
        };

        return new CbInspector(await factory.CreateConnectionAsync(ct));
    }

    /// <summary>Returns the number of ready messages of <paramref name="queue"/> (passive declare on a fresh channel).</summary>
    public async Task<uint> ReadyCountAsync(string queue, CancellationToken ct)
    {
        // A passive declare of a missing queue closes its channel, so every call gets its own.
        await using IChannel channel = await _connection.CreateChannelAsync(cancellationToken: ct);
        QueueDeclareOk ok = await channel.QueueDeclarePassiveAsync(queue, ct);
        return ok.MessageCount;
    }

    /// <summary>Polls the ready count of <paramref name="queue"/> until <paramref name="predicate"/> holds or the limit passes.</summary>
    /// <returns><see langword="true"/> when the predicate held within <paramref name="timeout"/>.</returns>
    public async Task<bool> WaitForReadyAsync(
        string queue, Func<uint, bool> predicate, TimeSpan timeout, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(predicate);

        long started = Stopwatch.GetTimestamp();
        while (true)
        {
            if (predicate(await ReadyCountAsync(queue, ct)))
            {
                return true;
            }

            if (Stopwatch.GetElapsedTime(started) >= timeout)
            {
                return false;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(200), ct);
        }
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        using var closeCts = new CancellationTokenSource(CloseWindow);
        try
        {
            await _connection.CloseAsync(closeCts.Token);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || closeCts.IsCancellationRequested)
        {
            TestContext.Current.TestOutputHelper?.WriteLine($"Inspector close failed: {ex.GetType().Name}");
        }
        finally
        {
            _connection.Dispose();
        }
    }
}

// ── Bus ─────────────────────────────────────────────────────────────────────────

/// <summary>The kind of scenario consumer an endpoint registers.</summary>
internal enum CbEndpointKind
{
    /// <summary>Waits for the gate, then records the message as handled.</summary>
    Gated,

    /// <summary>Waits for the gate, then publishes a <see cref="CbEcho"/> through the bus.</summary>
    Republishing,

    /// <summary>Fails every delivery until <see cref="CbScenario.Succeed"/> is set.</summary>
    Failing,
}

/// <summary>Knobs of <see cref="CbBusFactory.StartAsync"/>.</summary>
/// <param name="Kind">The consumer kind.</param>
/// <param name="SourceQueue">The endpoint queue.</param>
/// <param name="PrefetchCount">The endpoint prefetch.</param>
/// <param name="MaxPendingPublishes">The bounded outgoing channel size, or null for the default.</param>
/// <param name="SideExchange">Exchange the bus publishes <see cref="CbSideEvent"/> to.</param>
/// <param name="SideQueue">Queue bound to <paramref name="SideExchange"/>.</param>
/// <param name="EchoExchange">Exchange the consumer publishes <see cref="CbEcho"/> to.</param>
/// <param name="EchoQueue">Queue bound to <paramref name="EchoExchange"/>.</param>
/// <param name="RedeliveryInterval">The single delayed redelivery interval, or null for none.</param>
/// <param name="ConfirmTimeout">The delayed redelivery confirm timeout, or null for the default.</param>
internal sealed record CbBusOptions(
    CbEndpointKind Kind,
    string SourceQueue,
    ushort PrefetchCount,
    int? MaxPendingPublishes = null,
    string? SideExchange = null,
    string? SideQueue = null,
    string? EchoExchange = null,
    string? EchoQueue = null,
    TimeSpan? RedeliveryInterval = null,
    TimeSpan? ConfirmTimeout = null);

/// <summary>A hosted bus whose disposal stops the host with a bounded wait.</summary>
internal sealed class CbBus(IHost host) : IAsyncDisposable
{
    private static readonly TimeSpan StopWindow = TimeSpan.FromSeconds(30);

    private int _disposed;

    /// <summary>Gets the running host.</summary>
    public IHost Host { get; } = host;

    /// <summary>Gets the bus.</summary>
    public IBus Bus => Host.Services.GetRequiredService<IBus>();

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        using var stopCts = new CancellationTokenSource(StopWindow);
        try
        {
            await Host.StopAsync(stopCts.Token).WaitAsync(StopWindow);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || stopCts.IsCancellationRequested)
        {
            TestContext.Current.TestOutputHelper?.WriteLine($"Bus stop failed: {ex.GetType().Name}");
        }

        try
        {
            // Never the synchronous Dispose: the bus drains its outgoing channel without a token on that path.
            await ((IAsyncDisposable)Host).DisposeAsync().AsTask().WaitAsync(StopWindow);
        }
        catch (Exception ex) when (ex is TimeoutException or InvalidOperationException)
        {
            TestContext.Current.TestOutputHelper?.WriteLine($"Bus dispose failed: {ex.GetType().Name}");
        }
    }
}

/// <summary>Builds and starts the scenario buses.</summary>
internal static class CbBusFactory
{
    /// <summary>Builds and starts a bus for <paramref name="options"/>; a start failure releases the host and rethrows.</summary>
    public static async Task<CbBus> StartAsync(
        string connectionString,
        CbScenario scenario,
        CbLogCapture logs,
        CbBusOptions options,
        CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        ArgumentNullException.ThrowIfNull(scenario);
        ArgumentNullException.ThrowIfNull(logs);
        ArgumentNullException.ThrowIfNull(options);

        IHost host = Host.CreateDefaultBuilder()
            .ConfigureLogging(logging =>
            {
                logging.ClearProviders();
                logging.SetMinimumLevel(LogLevel.Warning);
                logging.AddProvider(logs);
            })
            .ConfigureServices(services =>
            {
                services.AddSingleton(scenario);
                services.AddSingleton(logs);
                services.AddScoped<CbGatedConsumer>();
                services.AddScoped<CbRepublishingConsumer>();
                services.AddScoped<CbFailingConsumer>();

                if (options.MaxPendingPublishes is { } maxPending)
                {
                    // Registered BEFORE AddBareWire, whose registration must not replace it.
                    services.AddSingleton(new PublishFlowControlOptions { MaxPendingPublishes = maxPending });
                }

                services.AddBareWire(_ => { });
                services.AddBareWireJsonSerializer();

                services.AddBareWireRabbitMq(rmq =>
                {
                    rmq.Host(connectionString);

                    if (options.SideExchange is { } sideExchange)
                    {
                        rmq.MapExchange<CbSideEvent>(sideExchange);
                    }

                    if (options.EchoExchange is { } echoExchange)
                    {
                        rmq.MapExchange<CbEcho>(echoExchange);
                    }

                    rmq.ConfigureTopology(t => ConfigureTopology(t, options));

                    if (options.ConfirmTimeout is { } confirmTimeout)
                    {
                        rmq.DelayedRedeliveryConfirmTimeout(confirmTimeout);
                    }

                    rmq.ReceiveEndpoint(options.SourceQueue, e =>
                    {
                        e.PrefetchCount = options.PrefetchCount;
                        e.RetryCount = 0;

                        if (options.RedeliveryInterval is { } interval)
                        {
                            e.UseDelayedRedelivery(d => d.Intervals(interval));
                        }

                        switch (options.Kind)
                        {
                            case CbEndpointKind.Gated:
                                e.Consumer<CbGatedConsumer, CbPing>();
                                break;
                            case CbEndpointKind.Republishing:
                                e.Consumer<CbRepublishingConsumer, CbPing>();
                                break;
                            default:
                                e.Consumer<CbFailingConsumer, CbPing>();
                                break;
                        }
                    });
                });
            })
            .Build();

        try
        {
            await host.StartAsync(ct);
            return new CbBus(host);
        }
        catch
        {
            await ReleaseQuietlyAsync(host);
            throw;
        }
    }

    private static void ConfigureTopology(ITopologyConfigurator t, CbBusOptions options)
    {
        if (options.Kind == CbEndpointKind.Failing)
        {
            // Quorum with a generous delivery limit: the Nack(requeue) loop must not exhaust the default limit.
            t.DeclareQueue(options.SourceQueue, durable: true, autoDelete: false, q =>
            {
                q.Argument("x-queue-type", "quorum");
                q.Argument("x-delivery-limit", 1000);
            });
        }
        else
        {
            t.DeclareQueue(options.SourceQueue, durable: true, autoDelete: false);
        }

        if (options.SideExchange is { } side && options.SideQueue is { } sideQueue)
        {
            t.DeclareExchange(side, ExchangeType.Fanout, durable: false);
            t.DeclareQueue(sideQueue, durable: false, autoDelete: false);
            t.BindExchangeToQueue(side, sideQueue, string.Empty);
        }

        if (options.EchoExchange is { } echo && options.EchoQueue is { } echoQueue)
        {
            t.DeclareExchange(echo, ExchangeType.Fanout, durable: false);
            t.DeclareQueue(echoQueue, durable: false, autoDelete: false);
            t.BindExchangeToQueue(echo, echoQueue, string.Empty);
        }

        if (options.RedeliveryInterval is { } interval)
        {
            t.DeclareDelayedRedelivery(options.SourceQueue, d => d.Intervals(interval));
        }
    }

    private static async Task ReleaseQuietlyAsync(IHost host)
    {
        try
        {
            await ((IAsyncDisposable)host).DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(30));
        }
        catch (Exception ex) when (ex is TimeoutException or InvalidOperationException)
        {
            TestContext.Current.TestOutputHelper?.WriteLine($"Host release failed: {ex.GetType().Name}");
        }
    }
}
