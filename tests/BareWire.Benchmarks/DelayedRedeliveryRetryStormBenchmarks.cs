using BenchmarkDotNet.Attributes;

namespace BareWire.Benchmarks;

/// <summary>
/// Measures the worst case for delayed redelivery: every message fails on every delivery, so each one is
/// redelivered through both levels and then dead-lettered (three deliveries and two redeliveries per message).
/// </summary>
/// <remarks>
/// <para>
/// The endpoint dispatches per key on four lanes. The ordering keys come from a deterministic pool of 64 values, so
/// every benchmark process sees the same distribution over the lanes. The transport puts each redelivered copy
/// back on the consume channel; the copies are built ahead of time, so nothing is built or parsed on the measured
/// path. <see cref="ConfirmDelayMs"/> simulates the broker confirm round trip of a redelivery request.
/// </para>
/// <para>
/// <see cref="NoStage_Failure_Ordered"/> is the baseline of one failing delivery on the same endpoint without the
/// stage. Allocation per delivery of the storm is
/// <c>RetryStorm_TwoLevels / 3 - NoStage_Failure_Ordered</c>, computed for <see cref="ConfirmDelayMs"/> = 0 only:
/// the confirm delay is a task delay with a token, which allocates in the fake transport and so makes the
/// allocation of the two variants not comparable. At two milliseconds the variants report throughput only.
/// The outbox variant is reported separately.
/// </para>
/// <para>
/// This class is a diagnostic tool; CI does not gate merges on its results.
/// </para>
/// </remarks>
[SimpleJob(launchCount: 1, warmupCount: 3, iterationCount: 15)]
[MemoryDiagnoser(displayGenColumns: true)]
#pragma warning disable CA1001 // BenchmarkDotNet lifecycle: disposal is handled by [GlobalCleanup].
public class DelayedRedeliveryRetryStormBenchmarks
#pragma warning restore CA1001
{
    private const int MessageCount = 10_000;

    private static readonly TimeSpan BaselineDeadline = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan StormDeadline = TimeSpan.FromSeconds(120);

    private DelayedRedeliveryBenchmarkHarness? _baseline;
    private DelayedRedeliveryBenchmarkHarness? _storm;
    private DelayedRedeliveryBenchmarkHarness? _outboxStorm;

    /// <summary>Gets or sets the simulated confirm round trip of a redelivery request, in milliseconds.</summary>
    [Params(0, 2)]
    public int ConfirmDelayMs { get; set; }

    /// <summary>Releases the harness of every variant that was created.</summary>
    [GlobalCleanup]
    public void Cleanup()
    {
        _baseline?.Dispose();
        _storm?.Dispose();
        _outboxStorm?.Dispose();
    }

    /// <summary>Releases the per-iteration objects of every variant that was created.</summary>
    [IterationCleanup]
    public void CleanupIteration()
    {
        _baseline?.CleanupIteration();
        _storm?.CleanupIteration();
        _outboxStorm?.CleanupIteration();
    }

    /// <summary>Creates the transport and the runner outside the measured region.</summary>
    [IterationSetup(Target = nameof(NoStage_Failure_Ordered))]
    public void Prepare_NoStage_Failure_Ordered()
    {
        _baseline ??= new DelayedRedeliveryBenchmarkHarness(new DelayedRedeliveryBenchmarkOptions
        {
            MessageCount = MessageCount,
            Fails = true,
            Ordered = true,
            ConfirmDelayMs = ConfirmDelayMs,
            Deadline = BaselineDeadline,
        });
        _baseline.PrepareIteration();
    }

    /// <summary>Creates the transport and the runner outside the measured region.</summary>
    [IterationSetup(Target = nameof(RetryStorm_TwoLevels))]
    public void Prepare_RetryStorm_TwoLevels()
    {
        _storm ??= new DelayedRedeliveryBenchmarkHarness(StormOptions(outbox: false));
        _storm.PrepareIteration();
    }

    /// <summary>Creates the transport and the runner outside the measured region.</summary>
    [IterationSetup(Target = nameof(Outbox_RetryStorm_TwoLevels))]
    public void Prepare_Outbox_RetryStorm_TwoLevels()
    {
        _outboxStorm ??= new DelayedRedeliveryBenchmarkHarness(StormOptions(outbox: true));
        _outboxStorm.PrepareIteration();
    }

    /// <summary>
    /// Baseline: one failing delivery per message on the ordered endpoint, without the stage. Reported per source
    /// message.
    /// </summary>
    /// <returns>A task that completes when every message is settled.</returns>
    [Benchmark(Baseline = true, OperationsPerInvoke = MessageCount)]
    public Task NoStage_Failure_Ordered() => _baseline!.RunIterationAsync();

    /// <summary>
    /// Every message fails three times and is redelivered through both levels. Reported per source message, so the
    /// allocation of one delivery is the reported value divided by three.
    /// </summary>
    /// <returns>A task that completes when every delivery is settled.</returns>
    [Benchmark(OperationsPerInvoke = MessageCount)]
    public Task RetryStorm_TwoLevels() => _storm!.RunIterationAsync();

    /// <summary>
    /// <see cref="RetryStorm_TwoLevels"/> with the in-memory outbox middleware around the consumer. Reported
    /// separately and without a threshold.
    /// </summary>
    /// <returns>A task that completes when every delivery is settled.</returns>
    [Benchmark(OperationsPerInvoke = MessageCount)]
    public Task Outbox_RetryStorm_TwoLevels() => _outboxStorm!.RunIterationAsync();

    private DelayedRedeliveryBenchmarkOptions StormOptions(bool outbox) => new()
    {
        MessageCount = MessageCount,
        StageActive = true,
        Fails = true,
        ReinsertCopies = true,
        Ordered = true,
        WithOutbox = outbox,
        ConfirmDelayMs = ConfirmDelayMs,
        Deadline = StormDeadline,
    };
}
