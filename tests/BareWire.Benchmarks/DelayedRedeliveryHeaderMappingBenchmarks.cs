using System.Text;
using BareWire.Abstractions.Transport;
using BareWire.Transport.RabbitMQ;
using BareWire.Transport.RabbitMQ.Internal;
using BenchmarkDotNet.Attributes;
using RabbitMQ.Client;

namespace BareWire.Benchmarks;

/// <summary>
/// Measures the receive-side header mapping of the RabbitMQ transport for a first delivery and for a delayed
/// redelivery copy, which arrives with the dead-letter bookkeeping headers of the broker and the level counter.
/// </summary>
/// <remarks>
/// <para>
/// Both mapping benchmarks do what the consumer does after mapping: they add the routing key, the exchange and the
/// consumer channel identifier to the result, because that is where a dictionary that was sized for the mapped
/// headers has to grow. Header values reach the mapper as byte arrays, which is how the broker client delivers them.
/// </para>
/// <para>
/// A copy carries the level counter and no broker redelivered flag (the copy is a fresh publication). At setup the
/// class prints, once, the number of entries and the capacity of the mapped dictionary for both inputs; the
/// numbers are observed, not assumed.
/// </para>
/// <para>
/// This class is a diagnostic tool; CI does not gate merges on its results.
/// </para>
/// </remarks>
[SimpleJob(launchCount: 1, warmupCount: 3, iterationCount: 15)]
[MemoryDiagnoser(displayGenColumns: true)]
public class DelayedRedeliveryHeaderMappingBenchmarks
{
    private const string RoutingKey = "orders.created";
    private const string Exchange = "orders";
    private const string ConsumerChannelId = "channel-1";

    private RabbitMqHeaderMapper _mapper = null!;
    private BasicProperties _firstDelivery = null!;
    private BasicProperties _redeliveredCopy = null!;
    private Dictionary<string, string> _copySourceHeaders = null!;

    /// <summary>Builds both inputs once and prints the shape of the mapped dictionaries.</summary>
    [GlobalSetup]
    public void Setup()
    {
        Guid[] ids = DeterministicMessageIds.Create(2);
        _mapper = new RabbitMqHeaderMapper(config: null);

        _firstDelivery = new BasicProperties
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

        // The headers of the original, as the consumer hands them to the core.
        _copySourceHeaders = MapAsConsumer(_firstDelivery);

        // The copy the transport publishes for level one, as the broker delivers it back after the delay.
        (Dictionary<string, string> copyHeaders, int deferrals) =
            DelayedRedeliveryCopyHeaders.Build(_copySourceHeaders, 1);
        (BasicProperties copyProperties, Dictionary<string, object?> wireHeaders) =
            _mapper.MapOutboundForDelayedRedelivery(copyHeaders, 1, deferrals);

        var arrived = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (KeyValuePair<string, object?> entry in wireHeaders)
        {
            arrived[entry.Key] = entry.Value is string text ? Utf8(text) : entry.Value;
        }

        arrived["x-first-death-queue"] = Utf8("orders.delay.1s");
        arrived["x-first-death-reason"] = Utf8("expired");
        arrived["x-first-death-exchange"] = Utf8("orders.delay");
        arrived["x-last-death-queue"] = Utf8("orders.delay.1s");
        arrived["x-last-death-reason"] = Utf8("expired");
        arrived["x-last-death-exchange"] = Utf8("orders.delay");
        arrived["x-death"] = new List<object>
        {
            new Dictionary<string, object>(StringComparer.Ordinal)
            {
                ["count"] = 1L,
                ["reason"] = Utf8("expired"),
                ["queue"] = Utf8("orders.delay.1s"),
                ["exchange"] = Utf8("orders.delay"),
                ["time"] = new AmqpTimestamp(1_700_000_000L),
                ["routing-keys"] = new List<object> { Utf8("orders.delay.1s") },
            },
        };

        copyProperties.Headers = arrived;
        _redeliveredCopy = copyProperties;

        PrintShape("first delivery", MapAsConsumer(_firstDelivery));
        PrintShape("redelivered copy", MapAsConsumer(_redeliveredCopy));
        Console.WriteLine(
            $"// DelayedRedelivery header probe [copy source headers handed to the copy builder]: " +
            $"entries={_copySourceHeaders.Count} capacity={_copySourceHeaders.EnsureCapacity(0)}");
        Console.WriteLine(
            $"// DelayedRedelivery header probe [copy headers built for level 1]: entries={copyHeaders.Count} " +
            $"capacity={copyHeaders.EnsureCapacity(0)} wire entries={wireHeaders.Count}");
    }

    /// <summary>Baseline: maps a first delivery and adds the consumer's routing headers.</summary>
    /// <returns>The headers handed to the core.</returns>
    [Benchmark(Baseline = true)]
    public Dictionary<string, string> MapInbound_FirstDelivery() => MapAsConsumer(_firstDelivery);

    /// <summary>
    /// Maps a delayed redelivery copy (level counter, dead-letter bookkeeping headers and the death history of the
    /// broker) and adds the consumer's routing headers.
    /// </summary>
    /// <returns>The headers handed to the core.</returns>
    [Benchmark]
    public Dictionary<string, string> MapInbound_RedeliveredCopy() => MapAsConsumer(_redeliveredCopy);

    /// <summary>
    /// Informational: builds the headers of a level one copy on the send side. Not part of any threshold.
    /// </summary>
    /// <returns>The AMQP properties and headers of the copy.</returns>
    [Benchmark]
    public (BasicProperties Props, Dictionary<string, object?> Headers) BuildCopyHeaders()
    {
        (Dictionary<string, string> headers, int deferrals) =
            DelayedRedeliveryCopyHeaders.Build(_copySourceHeaders, 1);
        return _mapper.MapOutboundForDelayedRedelivery(headers, 1, deferrals);
    }

    private Dictionary<string, string> MapAsConsumer(BasicProperties properties)
    {
        Dictionary<string, string> headers = _mapper.MapInbound(properties);
        headers["BW-RoutingKey"] = RoutingKey;
        headers["BW-Exchange"] = Exchange;
        headers["BW-ConsumerChannelId"] = ConsumerChannelId;
        return headers;
    }

    private static void PrintShape(string label, Dictionary<string, string> headers)
    {
        string levelCounter = headers.GetValueOrDefault(DelayedRedeliveryHeaders.Count) ?? "none";
        Console.WriteLine(
            $"// DelayedRedelivery header probe [{label}, after consumer headers]: entries={headers.Count} " +
            $"capacity={headers.EnsureCapacity(0)} levelCounter={levelCounter}");
    }

    private static byte[] Utf8(string value) => Encoding.UTF8.GetBytes(value);
}
