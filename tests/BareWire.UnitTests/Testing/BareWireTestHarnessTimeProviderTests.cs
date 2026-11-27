using System.Reflection;
using System.Text;
using AwesomeAssertions;
using BareWire.Abstractions;
using BareWire.Abstractions.Configuration;
using BareWire.Abstractions.Transport;
using BareWire.Testing;
using BareWire.Transport.InMemory;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace BareWire.UnitTests.Testing;

public sealed class BareWireTestHarnessTimeProviderTests
{
    private const string Queue = "redelivery-probe";
    private static readonly TimeSpan WaitTimeout = TimeSpan.FromSeconds(10);

    private static Task<BareWireTestHarness> CreateHarnessAsync(TimeProvider? time) =>
        BareWireTestHarness.CreateAsync(
            null,
            null,
            null,
            t =>
            {
                t.ConfigureTopology(topo => topo.DeclareQueue(Queue));
                t.DrainTimeout(TimeSpan.FromSeconds(1));
            },
            time,
            TestContext.Current.CancellationToken);

    /// <summary>
    /// Sends one message to the probe queue (when requested) and consumes the next delivery. The caller must
    /// hold the returned enumerator until the end of the test, so the consume loop does not sweep an in-flight
    /// entry before it is redelivered.
    /// </summary>
    private static async Task<(InboundMessage Message, IAsyncEnumerator<InboundMessage> Enumerator)> SendAndConsumeOneAsync(
        InMemoryTransportAdapter adapter, IAsyncEnumerator<InboundMessage>? enumerator = null, bool send = true)
    {
        if (send)
        {
            IReadOnlyList<SendResult> sent = await adapter.SendBatchAsync(
                [new OutboundMessage(Queue, new Dictionary<string, string>(), Encoding.UTF8.GetBytes("{}"), "application/json")],
                TestContext.Current.CancellationToken);
            sent[0].IsConfirmed.Should().BeTrue();
        }

        enumerator ??= adapter.ConsumeAsync(Queue, new FlowControlOptions(), TestContext.Current.CancellationToken)
            .GetAsyncEnumerator(TestContext.Current.CancellationToken);
        (await enumerator.MoveNextAsync().AsTask().WaitAsync(WaitTimeout, TestContext.Current.CancellationToken))
            .Should().BeTrue();
        return (enumerator.Current, enumerator);
    }

    [Fact]
    public async Task CreateAsync_WithTimeProvider_AdvanceDrivesDelayedRedelivery()
    {
        var time = new FakeTimeProvider();
        await using BareWireTestHarness harness = await CreateHarnessAsync(time);
        var adapter = (InMemoryTransportAdapter)harness.Adapter.Inner;
        adapter.DelayedRedeliveryTimeProvider.Should().BeSameAs(time);
        adapter.EffectiveTimeProvider.Should().BeSameAs(TimeProvider.System);

        (InboundMessage original, IAsyncEnumerator<InboundMessage> enumerator) = await SendAndConsumeOneAsync(adapter);
        await using (enumerator)
        {
            await adapter.RedeliverAsync(original, level: 1, TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
            original.Dispose();
            adapter.PendingDelayedRedeliveryCount.Should().Be(1);

            time.Advance(TimeSpan.FromSeconds(29));
            adapter.PendingDelayedRedeliveryCount.Should().Be(1);
            time.Advance(TimeSpan.FromSeconds(1));
            adapter.PendingDelayedRedeliveryCount.Should().Be(0);

            (InboundMessage copy, _) = await SendAndConsumeOneAsync(adapter, enumerator, send: false);
            copy.Headers[DelayedRedeliveryHeaders.Count].Should().Be("1");

            // Settle and release the copy before the harness is disposed so DisposeAsync does not wait the drain budget.
            await adapter.SettleAsync(SettlementAction.Ack, copy, TestContext.Current.CancellationToken);
            copy.Dispose();
        }
    }

    [Fact]
    public async Task CreateAsync_WithoutTimeProvider_RedeliveryUsesSystemTime()
    {
        await using BareWireTestHarness harness = await CreateHarnessAsync(null);
        var adapter = (InMemoryTransportAdapter)harness.Adapter.Inner;

        adapter.DelayedRedeliveryTimeProvider.Should().BeSameAs(TimeProvider.System);
    }

    [Fact]
    public async Task DisposeAsync_WithFakeClockAndPendingRedelivery_CompletesWithoutAdvance()
    {
        var time = new FakeTimeProvider();
        BareWireTestHarness harness = await CreateHarnessAsync(time);
        var adapter = (InMemoryTransportAdapter)harness.Adapter.Inner;
        using var consumeCts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);

        IAsyncEnumerator<InboundMessage> enumerator = adapter.ConsumeAsync(Queue, new FlowControlOptions(), consumeCts.Token)
            .GetAsyncEnumerator(consumeCts.Token);
        (InboundMessage original, _) = await SendAndConsumeOneAsync(adapter, enumerator, send: true);
        await adapter.RedeliverAsync(original, level: 1, TimeSpan.FromMinutes(5), TestContext.Current.CancellationToken);
        original.Dispose();
        adapter.PendingDelayedRedeliveryCount.Should().Be(1);

        // Stop the consume loop first, then dispose: the drain runs on the real clock (not the fake one),
        // so it is bounded by the 1 s DrainTimeout and never needs Advance.
        await consumeCts.CancelAsync();
        try
        {
            await enumerator.DisposeAsync();
        }
        catch (OperationCanceledException)
        {
            // expected: the enumeration was cancelled
        }

        await harness.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);

        adapter.PendingDelayedRedeliveryCount.Should().Be(0);
    }

    [Fact]
    public async Task SeamSet_WithRealInMemoryInner_MirrorsDelayedRedelivery()
    {
        await using BareWireTestHarness harness = await CreateHarnessAsync(null);

        typeof(IDelayedRedeliveryTransport).IsInstanceOfType(harness.Adapter.Inner).Should().BeTrue();
        typeof(IDelayedRedeliveryTransport).IsInstanceOfType(harness.Adapter)
            .Should().Be(typeof(IDelayedRedeliveryTransport).IsInstanceOfType(harness.Adapter.Inner));
    }

    [Fact]
    public void PublicSurface_CreateAsync_HasNoTimeProviderOverload()
    {
        typeof(BareWireTestHarness).GetMethods(BindingFlags.Public | BindingFlags.Static)
            .Where(m => m.Name == nameof(BareWireTestHarness.CreateAsync))
            .SelectMany(m => m.GetParameters())
            .Should().NotContain(p => p.ParameterType == typeof(TimeProvider));
    }

    [Fact]
    public void PublicSurface_AddBareWireWithInMemory_HasNoTimeProviderOverload()
    {
        typeof(BareWire.InMemory.ServiceCollectionExtensions).GetMethods(BindingFlags.Public | BindingFlags.Static)
            .Where(m => m.Name == "AddBareWireWithInMemory")
            .SelectMany(m => m.GetParameters())
            .Should().NotContain(p => p.ParameterType == typeof(TimeProvider));
    }
}
