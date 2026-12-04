using AwesomeAssertions;
using BareWire.Transport.InMemory.Internal;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace BareWire.UnitTests.Transport.InMemory;

/// <summary>
/// Characterization tests freezing how the <c>BW-RedeliveryCount</c> header is produced today:
/// stripped from publisher input by <see cref="InMemoryHeaderSet.Stamp"/>, and materialized only by the
/// redelivery overlay built inside <see cref="InMemoryDelivery"/>.
/// </summary>
public sealed class InMemoryRedeliveryHeaderCharacterizationTests
{
    private static readonly TimeSpan WaitTimeout = TimeSpan.FromSeconds(10);

    private static readonly string[] AllowedReservedKeys =
    [
        InMemoryHeaderNames.MessageType,
        InMemoryHeaderNames.Exchange,
        InMemoryHeaderNames.RoutingKey,
    ];

    private static void AssertOnlyAllowListedReservedKeys(IReadOnlyDictionary<string, string> headers)
    {
        string[] reserved =
        [
            .. headers.Keys.Where(static k =>
                k.StartsWith(InMemoryHeaderNames.ReservedPrefix, StringComparison.OrdinalIgnoreCase)),
        ];

        reserved.Should().OnlyContain(k => AllowedReservedKeys.Contains(k, StringComparer.Ordinal));
        foreach (string allowed in AllowedReservedKeys)
        {
            reserved.Count(k => string.Equals(k, allowed, StringComparison.Ordinal)).Should().Be(1);
        }
    }

    [Fact]
    public void Stamp_PublisherSuppliesReservedHeadersInAnyCasing_KeepsOnlyAllowListedReservedKeys()
    {
        var publisherHeaders = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["BW-RedeliveryCount"] = "7",
            ["bw-redeliverycount"] = "8",
            ["Bw-redeliveryCount"] = "9",
            ["BW-MessageType"] = "T",
            ["bw-messagetype"] = "Spoof",
            ["bw-exchange"] = "spoof-ex",
            ["BW-Exchange"] = "spoof-ex",
            ["BW-RoutingKey"] = "spoof-rk",
            ["message-id"] = "m1",
        };

        InMemoryHeaderSet headers = InMemoryHeaderSet.Stamp(publisherHeaders, "ex", "rk", string.Empty);

        headers.ContainsKey("BW-RedeliveryCount").Should().BeFalse();
        headers.ContainsKey("bw-redeliverycount").Should().BeFalse();
        headers.ContainsKey("Bw-redeliveryCount").Should().BeFalse();
        headers.ContainsKey("bw-messagetype").Should().BeFalse();
        headers.ContainsKey("bw-exchange").Should().BeFalse();
        headers["BW-MessageType"].Should().Be("T");
        headers["BW-Exchange"].Should().Be("ex");
        headers["BW-RoutingKey"].Should().Be("rk");
        AssertOnlyAllowListedReservedKeys(headers);

        var delivery = new InMemoryDelivery(new byte[4], 4, headers);
        AssertOnlyAllowListedReservedKeys(delivery.InboundHeaders);
    }

    [Fact]
    public void Constructor_FirstDelivery_InboundHeadersIsStampedSetWithoutRedeliveryCount()
    {
        InMemoryHeaderSet headers = InMemoryHeaderSet.Stamp(
            new Dictionary<string, string> { [InMemoryHeaderNames.MessageId] = "m1" }, string.Empty, "q", string.Empty);

        var delivery = new InMemoryDelivery(new byte[4], 4, headers);

        delivery.InboundHeaders.Should().BeSameAs(delivery.Headers);
        delivery.InboundHeaders.ContainsKey(InMemoryHeaderNames.RedeliveryCount).Should().BeFalse();
    }

    [Fact]
    public void CreateRedelivery_Chained_OverlaysIncrementingCountAndKeepsHeaderSetAndMessageId()
    {
        InMemoryHeaderSet headers = InMemoryHeaderSet.Stamp(
            new Dictionary<string, string> { [InMemoryHeaderNames.MessageId] = "m1" }, string.Empty, "q", string.Empty);
        var d0 = new InMemoryDelivery(new byte[4], 4, headers);
        InMemoryDelivery d1 = d0.CreateRedelivery(new byte[4], 4);
        InMemoryDelivery d2 = d1.CreateRedelivery(new byte[4], 4);

        d1.InboundHeaders[InMemoryHeaderNames.RedeliveryCount].Should().Be("1");
        d2.InboundHeaders[InMemoryHeaderNames.RedeliveryCount].Should().Be("2");
        d2.Headers.Should().BeSameAs(d0.Headers);
        d2.MessageId.Should().Be("m1");
        d0.InboundHeaders.ContainsKey(InMemoryHeaderNames.RedeliveryCount).Should().BeFalse();
        d2.InboundHeaders.Count.Should().Be(d2.Headers.Count + 1);
    }

    [Fact]
    public async Task WriteReserved_DeliveryWithRedeliveryCount_PassesInstanceThroughAndExposesOverlayHeader()
    {
        var queue = new InMemoryQueue("q", 2, new FakeTimeProvider());
        queue.TryReserve().Should().Be(QueueReservationResult.Reserved);
        var written = new InMemoryDelivery(new byte[4], 4, InMemoryHeaderSet.Empty, redeliveryCount: 3);

        queue.WriteReserved(written);

        CancellationToken ct = TestContext.Current.CancellationToken;
        await using (IAsyncEnumerator<InMemoryDelivery> enumerator = queue.ReadAllAsync(ct).GetAsyncEnumerator(ct))
        {
            (await enumerator.MoveNextAsync().AsTask().WaitAsync(WaitTimeout, ct)).Should().BeTrue();
            InMemoryDelivery read = enumerator.Current;

            read.Should().BeSameAs(written);
            read.InboundHeaders[InMemoryHeaderNames.RedeliveryCount].Should().Be("3");
            queue.Occupancy.Should().Be(1);
        }

        queue.ReleaseSlot();
        queue.Occupancy.Should().Be(0);
    }
}
