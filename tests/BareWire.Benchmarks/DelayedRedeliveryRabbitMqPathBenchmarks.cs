using BareWire.Abstractions.Transport;
using BareWire.Transport.RabbitMQ;
using BareWire.Transport.RabbitMQ.Internal;
using BenchmarkDotNet.Attributes;
using RabbitMQ.Client;

namespace BareWire.Benchmarks;

/// <summary>
/// Measures the frame size check that the RabbitMQ transport runs on a delayed redelivery copy before it publishes
/// the copy.
/// </summary>
/// <remarks>
/// <para>
/// Building the headers of a level one copy costs about 1304 B per operation (the existing
/// <c>DelayedRedeliveryHeaderMappingBenchmarks.BuildCopyHeaders</c> benchmark, same job settings). This class
/// measures only the additional cost of the size check against the default <c>frame_max</c>; the reported
/// <c>Allocated</c> value is an extra cost on top of that baseline, not a replacement for it.
/// </para>
/// <para>
/// The input is built once during setup and no measured method builds headers. The class has no parameters, so no
/// internal type leaks into its public API.
/// </para>
/// <para>
/// Run it without a dry job and in process, for example
/// <c>--filter '*DelayedRedeliveryRabbitMqPath*' --inProcess</c>. This class is a diagnostic tool; CI does not
/// gate merges on its results.
/// </para>
/// </remarks>
[SimpleJob(launchCount: 1, warmupCount: 3, iterationCount: 15)]
[MemoryDiagnoser(displayGenColumns: true)]
public class DelayedRedeliveryRabbitMqPathBenchmarks
{
    /// <summary>The default <c>frame_max</c> of a RabbitMQ connection.</summary>
    private const uint DefaultFrameMax = 131072;

    private BasicProperties _copyProperties = null!;
    private Dictionary<string, object?> _copyWireHeaders = null!;

    /// <summary>Builds the level one copy once, the way the transport builds it before publishing.</summary>
    [GlobalSetup]
    public void Setup()
    {
        Guid[] ids = DeterministicMessageIds.Create(2);
        var mapper = new RabbitMqHeaderMapper(config: null);

        var sourceHeaders = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["BW-MessageId"] = ids[0].ToString(),
            ["BW-CorrelationId"] = ids[1].ToString(),
            ["BW-ContentType"] = "application/json",
            ["traceparent"] = "00-4bf92f3577b34da6a3ce929d0e0e4736-00f067aa0ba902b7-01",
            ["x-tenant-id"] = "acme-corp",
            ["x-environment"] = "production",
            ["x-region"] = "eu-west-1",
            ["x-version"] = "2",
        };

        (Dictionary<string, string> copyHeaders, int deferrals) = DelayedRedeliveryCopyHeaders.Build(sourceHeaders, 1);
        (_copyProperties, _copyWireHeaders) = mapper.MapOutboundForDelayedRedelivery(copyHeaders, 1, deferrals);

        // Fail fast on a broken input: the benchmark must measure the check on a copy that fits.
        if (DelayedRedeliveryHeaderSize.ExceedsFrameMax(_copyProperties, _copyWireHeaders, DefaultFrameMax))
        {
            throw new InvalidOperationException("The benchmark copy must fit in the default frame_max.");
        }

        Console.WriteLine($"// DelayedRedelivery frame check probe: wireHeaders={_copyWireHeaders.Count}");
    }

    /// <summary>Size check of a level one copy against the default frame_max; the input is built once.</summary>
    /// <returns><see langword="true"/> when the copy would exceed the frame size.</returns>
    [Benchmark]
    public bool ExceedsFrameMax_RedeliveredCopy() =>
        DelayedRedeliveryHeaderSize.ExceedsFrameMax(_copyProperties, _copyWireHeaders, DefaultFrameMax);
}
