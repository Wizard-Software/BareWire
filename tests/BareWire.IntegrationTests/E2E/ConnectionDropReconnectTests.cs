using System.Buffers;
using System.Diagnostics;
using System.Text.Json;
using AwesomeAssertions;
using BareWire.Abstractions;
using BareWire.Abstractions.Topology;
using BareWire.Abstractions.Transport;
using BareWire.Transport.RabbitMQ;
using Microsoft.Extensions.Logging.Abstractions;

namespace BareWire.IntegrationTests.E2E;

/// <summary>Represents a probe message used in reconnect tests.</summary>
public sealed record ReconnectProbeMessage(string ProbeId, string Phase);

/// <summary>
/// E2E tests for the broker connection-drop and automatic reconnect scenario.
///
/// <para>
/// Verifies that <see cref="RabbitMqTransportAdapter"/> with
/// <c>AutomaticRecoveryEnabled = true</c> resumes consumption of newly published messages
/// after all server-side connections are forcibly closed.
/// </para>
///
/// <para>
/// Drop mechanism: <c>rabbitmqctl close_all_connections</c> executed via
/// <c>docker exec</c> inside the RabbitMQ container. If Docker or the container are
/// unavailable, the test is skipped deterministically (<see cref="Assert.Skip"/>),
/// never silently green.
/// </para>
/// </summary>
[Trait("Category", "E2E")]
public sealed class ConnectionDropReconnectTests(AspireFixture fixture)
    : IClassFixture<AspireFixture>
{
    // ── Helpers ───────────────────────────────────────────────────────────────

    private RabbitMqTransportAdapter CreateAdapter(bool automaticRecovery = true, TimeSpan? recoveryInterval = null) =>
        new(
            new RabbitMqTransportOptions
            {
                ConnectionString = fixture.GetRabbitMqConnectionString(),
                AutomaticRecoveryEnabled = automaticRecovery,
                NetworkRecoveryInterval = recoveryInterval ?? TimeSpan.FromSeconds(2),
            },
            NullLogger<RabbitMqTransportAdapter>.Instance);

    private static async Task<(string ExchangeName, string QueueName)> DeploySimpleTopologyAsync(
        RabbitMqTransportAdapter adapter,
        string suffix,
        CancellationToken ct)
    {
        string exchangeName = $"e2e-rc-ex-{suffix}";
        string queueName = $"e2e-rc-q-{suffix}";

        var configurator = new RabbitMqTopologyConfigurator();
        configurator.DeclareExchange(exchangeName, ExchangeType.Direct, durable: false, autoDelete: false);
        configurator.DeclareQueue(queueName, durable: false, autoDelete: false);
        configurator.BindExchangeToQueue(exchangeName, queueName, routingKey: queueName);
        await adapter.DeployTopologyAsync(configurator.Build(), ct);

        return (exchangeName, queueName);
    }

    private static byte[] SerializeToJson<T>(T value) =>
        JsonSerializer.SerializeToUtf8Bytes(value);

    private static T DeserializeFromSequence<T>(ReadOnlySequence<byte> body)
    {
        if (body.IsSingleSegment)
        {
            return JsonSerializer.Deserialize<T>(body.FirstSpan)
                ?? throw new InvalidOperationException($"Failed to deserialize {typeof(T).Name}.");
        }

        byte[] buffer = new byte[body.Length];
        int offset = 0;
        foreach (ReadOnlyMemory<byte> segment in body)
        {
            segment.Span.CopyTo(buffer.AsSpan(offset));
            offset += segment.Length;
        }

        return JsonSerializer.Deserialize<T>(buffer)
            ?? throw new InvalidOperationException($"Failed to deserialize {typeof(T).Name}.");
    }

    private static FlowControlOptions StandardFlow() =>
        new() { MaxInFlightMessages = 10, InternalQueueCapacity = 100 };

    private static async Task<InboundMessage> ConsumeOneAsync(
        RabbitMqTransportAdapter adapter,
        string queueName,
        CancellationToken ct)
    {
        await foreach (InboundMessage msg in adapter.ConsumeAsync(queueName, StandardFlow(), ct))
        {
            return msg;
        }

        throw new InvalidOperationException("The consumption stream ended before a message was delivered.");
    }

    // Aspire resource name of the default RabbitMQ broker (tests/BareWire.AppHost). DCP names the container
    // "<resource>-<suffix>", so "rmq-" never matches the second broker "rmq44-".
    private const string RabbitMqResourceName = "rmq";

    /// <summary>
    /// Attempts to force-close all connections of the RabbitMQ broker this test is connected to via
    /// <c>docker exec rabbitmqctl</c>. The container is selected by the Aspire resource name of the default
    /// broker, so another running RabbitMQ container (e.g. the second broker of the same AppHost) is never
    /// touched; more than one candidate is reported as a skip rather than guessed. The client-facing port is
    /// an Aspire proxy port and does not identify the container. Returns <see langword="true"/> on success;
    /// <see langword="false"/> when Docker or the container are unavailable or the command returned a
    /// non-zero exit code.
    /// </summary>
    private static bool TryCloseAllConnections(out string skipReason)
    {
        skipReason = string.Empty;

        // Step 1: find the container of the default broker resource.
        List<string> candidates;
        try
        {
            (int exitCode, string output, string stderr) = RunDocker(
                ["ps", "--filter", "status=running", "--format", "{{.ID}} {{.Names}}"],
                timeoutMilliseconds: 10_000);

            if (exitCode != 0)
            {
                skipReason =
                    $"'docker ps' returned exit code {exitCode}: {stderr}. " +
                    "The reconnect test requires Docker with the RabbitMQ container — skipping deterministically.";
                return false;
            }

            candidates = FindContainersForResource(output, RabbitMqResourceName);
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            skipReason =
                $"Docker unavailable or threw an exception during 'docker ps': {ex.GetType().Name}: {ex.Message}. " +
                "The reconnect test requires Docker with a RabbitMQ container — skipping deterministically.";
            return false;
        }

        if (candidates.Count != 1)
        {
            skipReason =
                $"Expected exactly one running container of the Aspire resource '{RabbitMqResourceName}', " +
                $"found {candidates.Count}. Cannot identify the broker under test — skipping deterministically.";
            return false;
        }

        string containerId = candidates[0];

        // Step 2: execute rabbitmqctl close_all_connections inside that container.
        try
        {
            (int exitCode, _, string stderr) = RunDocker(
                ["exec", containerId, "rabbitmqctl", "close_all_connections", "test-reconnect-drop"],
                timeoutMilliseconds: 15_000);

            if (exitCode != 0)
            {
                skipReason =
                    $"'rabbitmqctl close_all_connections' returned exit code {exitCode}: {stderr}. " +
                    "Cannot force-drop the adapter connection — skipping deterministically.";
                return false;
            }
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            skipReason =
                $"Exception during 'docker exec rabbitmqctl close_all_connections': " +
                $"{ex.GetType().Name}: {ex.Message}. " +
                "The reconnect test requires access to the container — skipping deterministically.";
            return false;
        }

        return true;
    }

    // Returns the IDs of containers whose name is "<resource>-<suffix>" in 'docker ps' output of the form
    // "<id> <name>" per line.
    private static List<string> FindContainersForResource(string dockerPsOutput, string resourceName)
    {
        string prefix = resourceName + "-";
        var ids = new List<string>();
        foreach (string line in dockerPsOutput.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            string[] parts = line.Trim().Split(' ', 2, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 2 && parts[1].StartsWith(prefix, StringComparison.Ordinal))
            {
                ids.Add(parts[0]);
            }
        }

        return ids;
    }

    // Runs one docker command with an argument list (no shell parsing of a single command string).
    // A process that does not exit within the timeout is killed and reported with exit code -1.
    private static (int ExitCode, string StandardOutput, string StandardError) RunDocker(
        IReadOnlyList<string> arguments,
        int timeoutMilliseconds)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = "docker",
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (string argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        using var process = new Process { StartInfo = startInfo };
        process.Start();
        Task<string> stdout = process.StandardOutput.ReadToEndAsync();
        Task<string> stderr = process.StandardError.ReadToEndAsync();

        if (!process.WaitForExit(timeoutMilliseconds))
        {
            process.Kill(entireProcessTree: true);
            return (-1, string.Empty, $"docker {arguments[0]} did not exit within {timeoutMilliseconds} ms");
        }

        return (process.ExitCode, stdout.GetAwaiter().GetResult(), stderr.GetAwaiter().GetResult());
    }

    // ── E2E: Connection drop and automatic reconnect ──────────────────────────

    /// <summary>
    /// Verifies that the RabbitMQ adapter with <c>AutomaticRecoveryEnabled = true</c>
    /// automatically resumes consumption of new messages after all server-side connections
    /// are forcibly closed (<c>rabbitmqctl close_all_connections</c>).
    ///
    /// <para>
    /// Test phases:
    /// <list type="number">
    ///   <item>Publish and consume the first message (baseline verification before the drop).</item>
    ///   <item>
    ///     Force-close connections via <c>docker exec rabbitmqctl close_all_connections</c>.
    ///     If Docker or the container are unavailable, the test is skipped with an explicit reason.
    ///   </item>
    ///   <item>
    ///     Publish a new message after the drop; poll until it is received or the timeout
    ///     elapses — behavioural reconnect verification (no recovery-event listener).
    ///   </item>
    /// </list>
    /// </para>
    /// </summary>
    [Fact]
    public async Task ConnectionDrop_AdapterWithAutoRecovery_ResumesConsumptionAfterReconnect()
    {
        // Arrange — 30 s: covers the baseline phase + drop + waiting for reconnect (NetworkRecoveryInterval=2s)
        using CancellationTokenSource cts = new(TimeSpan.FromSeconds(30));

        // Adapter under test: auto-recovery enabled, short interval (2s) for determinism
        await using RabbitMqTransportAdapter adapter = CreateAdapter(
            automaticRecovery: true,
            recoveryInterval: TimeSpan.FromSeconds(2));

        string suffix = Guid.NewGuid().ToString("N");
        (string exchangeName, string queueName) = await DeploySimpleTopologyAsync(adapter, suffix, cts.Token);

        // ── Phase 1: baseline — message before the drop ───────────────────────

        byte[] phase1Body = SerializeToJson(new ReconnectProbeMessage(
            ProbeId: $"PROBE-{suffix[..8].ToUpperInvariant()}",
            Phase: "before-drop"));

        OutboundMessage phase1Outbound = new(
            routingKey: queueName,
            headers: new Dictionary<string, string>
            {
                ["BW-Exchange"] = exchangeName,
                ["X-Phase"] = "before-drop",
            },
            body: phase1Body,
            contentType: "application/json");

        await adapter.SendBatchAsync([phase1Outbound], cts.Token);
        InboundMessage phase1Received = await ConsumeOneAsync(adapter, queueName, cts.Token);

        // Baseline verification
        ReconnectProbeMessage phase1Msg = DeserializeFromSequence<ReconnectProbeMessage>(phase1Received.Body);
        phase1Msg.Phase.Should().Be("before-drop",
            because: "the baseline message must arrive before the forced drop");

        await adapter.SettleAsync(SettlementAction.Ack, phase1Received, cts.Token);
        phase1Received.Dispose();

        // ── Phase 2: forced connection drop ───────────────────────────────────

        // GAP-1: adapter._connection is private — we cannot close it directly.
        // Only option: rabbitmqctl close_all_connections via docker exec.
        // If unavailable → deterministic Skip, never silently green.
        if (!TryCloseAllConnections(out string skipReason))
        {
            Assert.Skip(skipReason);
            return;
        }

        // ── Phase 3: message after the drop — behavioural reconnect verification ──

        // Wait briefly for the drop to propagate to the adapter
        await Task.Delay(TimeSpan.FromMilliseconds(500), cts.Token);

        byte[] phase2Body = SerializeToJson(new ReconnectProbeMessage(
            ProbeId: $"PROBE-{suffix[..8].ToUpperInvariant()}",
            Phase: "after-reconnect"));

        OutboundMessage phase2Outbound = new(
            routingKey: queueName,
            headers: new Dictionary<string, string>
            {
                ["BW-Exchange"] = exchangeName,
                ["X-Phase"] = "after-reconnect",
            },
            body: phase2Body,
            contentType: "application/json");

        // Publish may require several retries while reconnecting
        bool published = false;
        for (int attempt = 0; attempt < 5 && !published; attempt++)
        {
            try
            {
                IReadOnlyList<SendResult> results = await adapter.SendBatchAsync([phase2Outbound], cts.Token);
                if (results.Count > 0 && results[0].IsConfirmed)
                {
                    published = true;
                }
                else
                {
                    await Task.Delay(TimeSpan.FromSeconds(1), cts.Token);
                }
            }
            catch (Exception)
            {
                // Adapter is reconnecting — wait and retry
                await Task.Delay(TimeSpan.FromSeconds(1), cts.Token);
            }
        }

        published.Should().BeTrue(
            because: "an adapter with auto-recovery enabled must be able to publish a message after reconnect");

        // Poll until the post-reconnect message arrives
        InboundMessage phase2Received = await ConsumeOneAsync(adapter, queueName, cts.Token);

        try
        {
            ReconnectProbeMessage phase2Msg = DeserializeFromSequence<ReconnectProbeMessage>(phase2Received.Body);
            phase2Msg.Phase.Should().Be("after-reconnect",
                because: "an adapter with auto-recovery enabled must resume consumption of new messages " +
                         "after automatic reconnect to the RabbitMQ broker");
        }
        finally
        {
            await adapter.SettleAsync(SettlementAction.Ack, phase2Received, cts.Token);
            phase2Received.Dispose();
        }
    }
}
