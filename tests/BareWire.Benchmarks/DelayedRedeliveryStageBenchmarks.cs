using System.Diagnostics;
using BenchmarkDotNet.Attributes;

namespace BareWire.Benchmarks;

/// <summary>
/// Measures what an endpoint pays for having delayed redelivery enabled: the context items the runner writes on
/// every message, the redelivery stage on the failure path with and without an activity listener, and the same
/// scenarios on top of the in-memory outbox middleware.
/// </summary>
/// <remarks>
/// <para>
/// Every variant consumes ten thousand messages on one sequential pump over a fake transport that advertises
/// delayed redelivery. Without a policy the runner creates no stage, so the baseline is the very same transport
/// and consumer with the policy left out.
/// </para>
/// <para>
/// Variants whose name ends in <c>WithActivityListener</c> use a counting instrumentation that starts real
/// activities and attach an <see cref="ActivityListener"/> to the BareWire source and to the benchmark source, so
/// the stage span is actually created, parented to the consume span and linked to it. The counters are printed
/// at the end of the run as evidence that the instrumented path was active.
/// </para>
/// <para>
/// At setup the class prints, once, the number of entries and the capacity of the context items dictionary for
/// each header shape, read by a middleware inside the pipeline. The numbers are observed, not assumed.
/// </para>
/// <para>
/// This class is a diagnostic tool; CI does not gate merges on its results.
/// </para>
/// </remarks>
[SimpleJob(launchCount: 1, warmupCount: 3, iterationCount: 15)]
[MemoryDiagnoser(displayGenColumns: true)]
#pragma warning disable CA1001 // BenchmarkDotNet lifecycle: disposal is handled by [GlobalCleanup].
public class DelayedRedeliveryStageBenchmarks
#pragma warning restore CA1001
{
    private const int MessageCount = 10_000;

    private readonly List<(string Label, DelayedRedeliveryBenchmarkHarness Harness)> _harnesses = [];

    private ActivityListener? _listener;
    private bool _listenerAdded;

    private DelayedRedeliveryBenchmarkHarness? _noStageSuccess;
    private DelayedRedeliveryBenchmarkHarness? _stageSuccessFirstDelivery;
    private DelayedRedeliveryBenchmarkHarness? _stageSuccessRedeliveredCopy;
    private DelayedRedeliveryBenchmarkHarness? _stageSuccessBrokerRequeue;
    private DelayedRedeliveryBenchmarkHarness? _noStageFailure;
    private DelayedRedeliveryBenchmarkHarness? _stageFailureScheduleOnly;
    private DelayedRedeliveryBenchmarkHarness? _noStageFailureListener;
    private DelayedRedeliveryBenchmarkHarness? _stageFailureScheduleOnlyListener;
    private DelayedRedeliveryBenchmarkHarness? _outboxNoStageSuccess;
    private DelayedRedeliveryBenchmarkHarness? _outboxStageSuccessFirstDelivery;
    private DelayedRedeliveryBenchmarkHarness? _outboxStageSuccessRedeliveredCopy;

    /// <summary>Prints the shape of the context items dictionary for each header shape, once.</summary>
    [GlobalSetup]
#pragma warning disable CA1822 // BenchmarkDotNet lifecycle methods must be instance methods.
    public void Setup()
#pragma warning restore CA1822
    {
        PrintItemsProbe("stage, first delivery", Options(stage: true));
        PrintItemsProbe(
            "stage, redelivered copy (level counter only)",
            Options(stage: true, shape: DelayedRedeliveryHeaderShape.RedeliveredCopy));
        PrintItemsProbe(
            "stage, broker requeue (redelivered flag only)",
            Options(stage: true, shape: DelayedRedeliveryHeaderShape.BrokerRequeue));
        PrintItemsProbe("outbox, no stage, first delivery", Options(outbox: true));
        PrintItemsProbe("outbox, stage, first delivery", Options(stage: true, outbox: true));
        PrintItemsProbe(
            "outbox, stage, redelivered copy (level counter only)",
            Options(stage: true, outbox: true, shape: DelayedRedeliveryHeaderShape.RedeliveredCopy));
    }

    /// <summary>Prints the instrumentation counters of the listener variants and releases everything.</summary>
    [GlobalCleanup]
    public void Cleanup()
    {
        foreach ((string label, DelayedRedeliveryBenchmarkHarness harness) in _harnesses)
        {
            DelayedRedeliveryCountingInstrumentation? counters = harness.CountingInstrumentation;
            if (counters is not null)
            {
                Console.WriteLine($"// DelayedRedelivery instrumentation counters [{label}]: {counters.Summarize()}");
            }

            harness.Dispose();
        }

        _harnesses.Clear();
        _listener?.Dispose();
        _listener = null;
    }

    /// <summary>Releases the per-iteration objects of every variant that was created.</summary>
    [IterationCleanup]
    public void CleanupIteration()
    {
        foreach ((_, DelayedRedeliveryBenchmarkHarness harness) in _harnesses)
        {
            harness.CleanupIteration();
        }
    }

    /// <summary>Creates the transport and the runner of this variant outside the measured region.</summary>
    [IterationSetup(Target = nameof(NoStage_Success))]
    public void Prepare_NoStage_Success() =>
        Prepare(ref _noStageSuccess, nameof(NoStage_Success), Options());

    /// <summary>Creates the transport and the runner of this variant outside the measured region.</summary>
    [IterationSetup(Target = nameof(StageActive_Success_FirstDelivery))]
    public void Prepare_StageActive_Success_FirstDelivery() =>
        Prepare(ref _stageSuccessFirstDelivery, nameof(StageActive_Success_FirstDelivery), Options(stage: true));

    /// <summary>Creates the transport and the runner of this variant outside the measured region.</summary>
    [IterationSetup(Target = nameof(StageActive_Success_RedeliveredCopy))]
    public void Prepare_StageActive_Success_RedeliveredCopy() =>
        Prepare(
            ref _stageSuccessRedeliveredCopy,
            nameof(StageActive_Success_RedeliveredCopy),
            Options(stage: true, shape: DelayedRedeliveryHeaderShape.RedeliveredCopy));

    /// <summary>Creates the transport and the runner of this variant outside the measured region.</summary>
    [IterationSetup(Target = nameof(StageActive_Success_BrokerRequeue))]
    public void Prepare_StageActive_Success_BrokerRequeue() =>
        Prepare(
            ref _stageSuccessBrokerRequeue,
            nameof(StageActive_Success_BrokerRequeue),
            Options(stage: true, shape: DelayedRedeliveryHeaderShape.BrokerRequeue));

    /// <summary>Creates the transport and the runner of this variant outside the measured region.</summary>
    [IterationSetup(Target = nameof(NoStage_Failure))]
    public void Prepare_NoStage_Failure() =>
        Prepare(ref _noStageFailure, nameof(NoStage_Failure), Options(fails: true));

    /// <summary>Creates the transport and the runner of this variant outside the measured region.</summary>
    [IterationSetup(Target = nameof(StageActive_Failure_ScheduleOnly))]
    public void Prepare_StageActive_Failure_ScheduleOnly() =>
        Prepare(
            ref _stageFailureScheduleOnly,
            nameof(StageActive_Failure_ScheduleOnly),
            Options(stage: true, fails: true));

    /// <summary>Creates the transport and the runner of this variant outside the measured region.</summary>
    [IterationSetup(Target = nameof(NoStage_Failure_WithActivityListener))]
    public void Prepare_NoStage_Failure_WithActivityListener()
    {
        EnsureListener();
        Prepare(
            ref _noStageFailureListener,
            nameof(NoStage_Failure_WithActivityListener),
            Options(fails: true, counting: true));
    }

    /// <summary>Creates the transport and the runner of this variant outside the measured region.</summary>
    [IterationSetup(Target = nameof(StageActive_Failure_ScheduleOnly_WithActivityListener))]
    public void Prepare_StageActive_Failure_ScheduleOnly_WithActivityListener()
    {
        EnsureListener();
        Prepare(
            ref _stageFailureScheduleOnlyListener,
            nameof(StageActive_Failure_ScheduleOnly_WithActivityListener),
            Options(stage: true, fails: true, counting: true));
    }

    /// <summary>Creates the transport and the runner of this variant outside the measured region.</summary>
    [IterationSetup(Target = nameof(Outbox_NoStage_Success))]
    public void Prepare_Outbox_NoStage_Success() =>
        Prepare(ref _outboxNoStageSuccess, nameof(Outbox_NoStage_Success), Options(outbox: true));

    /// <summary>Creates the transport and the runner of this variant outside the measured region.</summary>
    [IterationSetup(Target = nameof(Outbox_StageActive_Success_FirstDelivery))]
    public void Prepare_Outbox_StageActive_Success_FirstDelivery() =>
        Prepare(
            ref _outboxStageSuccessFirstDelivery,
            nameof(Outbox_StageActive_Success_FirstDelivery),
            Options(stage: true, outbox: true));

    /// <summary>Creates the transport and the runner of this variant outside the measured region.</summary>
    [IterationSetup(Target = nameof(Outbox_StageActive_Success_RedeliveredCopy))]
    public void Prepare_Outbox_StageActive_Success_RedeliveredCopy() =>
        Prepare(
            ref _outboxStageSuccessRedeliveredCopy,
            nameof(Outbox_StageActive_Success_RedeliveredCopy),
            Options(stage: true, outbox: true, shape: DelayedRedeliveryHeaderShape.RedeliveredCopy));

    /// <summary>Baseline: no delayed redelivery policy, first deliveries that succeed.</summary>
    /// <returns>A task that completes when every message is settled.</returns>
    [Benchmark(Baseline = true, OperationsPerInvoke = MessageCount)]
    public Task NoStage_Success() => _noStageSuccess!.RunIterationAsync();

    /// <summary>The stage is active and every message is a first delivery: one context item per message.</summary>
    /// <returns>A task that completes when every message is settled.</returns>
    [Benchmark(OperationsPerInvoke = MessageCount)]
    public Task StageActive_Success_FirstDelivery() => _stageSuccessFirstDelivery!.RunIterationAsync();

    /// <summary>
    /// The stage is active and every message is a redelivered copy that carries only the level counter, as a real
    /// copy does.
    /// </summary>
    /// <returns>A task that completes when every message is settled.</returns>
    [Benchmark(OperationsPerInvoke = MessageCount)]
    public Task StageActive_Success_RedeliveredCopy() => _stageSuccessRedeliveredCopy!.RunIterationAsync();

    /// <summary>
    /// The stage is active and every message carries only the broker redelivered flag, as after a broker requeue.
    /// </summary>
    /// <returns>A task that completes when every message is settled.</returns>
    [Benchmark(OperationsPerInvoke = MessageCount)]
    public Task StageActive_Success_BrokerRequeue() => _stageSuccessBrokerRequeue!.RunIterationAsync();

    /// <summary>Baseline of the failure path: no stage, the consumer throws and the message is rejected.</summary>
    /// <returns>A task that completes when every message is settled.</returns>
    [Benchmark(OperationsPerInvoke = MessageCount)]
    public Task NoStage_Failure() => _noStageFailure!.RunIterationAsync();

    /// <summary>
    /// The consumer throws and the stage schedules the first redelivery level; the copy is accepted but never
    /// delivered again.
    /// </summary>
    /// <returns>A task that completes when every message is settled.</returns>
    [Benchmark(OperationsPerInvoke = MessageCount)]
    public Task StageActive_Failure_ScheduleOnly() => _stageFailureScheduleOnly!.RunIterationAsync();

    /// <summary><see cref="NoStage_Failure"/> with an activity listener and the counting instrumentation.</summary>
    /// <returns>A task that completes when every message is settled.</returns>
    [Benchmark(OperationsPerInvoke = MessageCount)]
    public Task NoStage_Failure_WithActivityListener() => _noStageFailureListener!.RunIterationAsync();

    /// <summary>
    /// <see cref="StageActive_Failure_ScheduleOnly"/> with an activity listener and the counting instrumentation:
    /// the stage span is created, parented to the consume span and linked to it.
    /// </summary>
    /// <returns>A task that completes when every message is settled.</returns>
    [Benchmark(OperationsPerInvoke = MessageCount)]
    public Task StageActive_Failure_ScheduleOnly_WithActivityListener() =>
        _stageFailureScheduleOnlyListener!.RunIterationAsync();

    /// <summary>The in-memory outbox middleware without a stage, first deliveries that succeed.</summary>
    /// <returns>A task that completes when every message is settled.</returns>
    [Benchmark(OperationsPerInvoke = MessageCount)]
    public Task Outbox_NoStage_Success() => _outboxNoStageSuccess!.RunIterationAsync();

    /// <summary>The in-memory outbox middleware and an active stage, first deliveries that succeed.</summary>
    /// <returns>A task that completes when every message is settled.</returns>
    [Benchmark(OperationsPerInvoke = MessageCount)]
    public Task Outbox_StageActive_Success_FirstDelivery() => _outboxStageSuccessFirstDelivery!.RunIterationAsync();

    /// <summary>
    /// The in-memory outbox middleware and an active stage, redelivered copies that carry only the level counter:
    /// the realistic set of context items of a redelivered message on an outbox endpoint.
    /// </summary>
    /// <returns>A task that completes when every message is settled.</returns>
    [Benchmark(OperationsPerInvoke = MessageCount)]
    public Task Outbox_StageActive_Success_RedeliveredCopy() => _outboxStageSuccessRedeliveredCopy!.RunIterationAsync();

    private static DelayedRedeliveryBenchmarkOptions Options(
        bool stage = false,
        bool fails = false,
        bool outbox = false,
        bool counting = false,
        DelayedRedeliveryHeaderShape shape = DelayedRedeliveryHeaderShape.FirstDelivery) => new()
        {
            MessageCount = MessageCount,
            StageActive = stage,
            Fails = fails,
            WithOutbox = outbox,
            CountingInstrumentation = counting,
            Shape = shape,
        };

    private static void PrintItemsProbe(string label, DelayedRedeliveryBenchmarkOptions options)
    {
        using var probe = new DelayedRedeliveryBenchmarkHarness(options with { MessageCount = 1, Probe = true });
        probe.PrepareIteration();
        probe.RunIterationAsync().GetAwaiter().GetResult();
        probe.CleanupIteration();
        Console.WriteLine($"// DelayedRedelivery Items probe [{label}]: {probe.ProbeSummary}");
    }

    private void Prepare(
        ref DelayedRedeliveryBenchmarkHarness? slot,
        string label,
        DelayedRedeliveryBenchmarkOptions options)
    {
        if (slot is null)
        {
            slot = new DelayedRedeliveryBenchmarkHarness(options);
            _harnesses.Add((label, slot));
        }

        slot.PrepareIteration();
    }

    private void EnsureListener()
    {
        _listener ??= new ActivityListener
        {
            ShouldListenTo = static source =>
                source.Name is "BareWire" or DelayedRedeliveryCountingInstrumentation.SourceName,
            Sample = static (ref ActivityCreationOptions<ActivityContext> _) =>
                ActivitySamplingResult.AllDataAndRecorded,
            SampleUsingParentId = static (ref ActivityCreationOptions<string> _) =>
                ActivitySamplingResult.AllDataAndRecorded,
        };

        if (!_listenerAdded)
        {
            ActivitySource.AddActivityListener(_listener);
            _listenerAdded = true;
        }
    }
}
