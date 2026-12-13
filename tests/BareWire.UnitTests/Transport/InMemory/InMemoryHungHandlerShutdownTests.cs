using AwesomeAssertions;
using BareWire.Abstractions;
using BareWire.Abstractions.Configuration;
using BareWire.Abstractions.Transport;
using BareWire.Bus;
using BareWire.Serialization.Json;
using BareWire.Transport.InMemory;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace BareWire.UnitTests.Transport.InMemory;

/// <summary>
/// A consumer stays open while a handler works on its message, so a handler that never ends must not be able to hold
/// the stop of the bus or the disposal of the transport.
/// </summary>
public sealed class InMemoryHungHandlerShutdownTests
{
    private static readonly TimeSpan s_guard = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan s_settlementBudget = TimeSpan.FromMilliseconds(50);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StopAsync_HandlerNeverEnds_StopIsBoundedAndDisposalReleasesTheMessage(bool ordered)
    {
        // Arrange
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        ServiceProvider provider = NewProvider(entered, ordered);
        var adapter = (InMemoryTransportAdapter)provider.GetRequiredService<ITransportAdapter>();
        adapter.SettlementBudget = s_settlementBudget;
        IBusControl bus = provider.GetRequiredService<IBusControl>();
        await bus.StartAsync(TestContext.Current.CancellationToken);
        var headers = new Dictionary<string, string> { ["BW-Exchange"] = string.Empty, ["key"] = "k" };
        await adapter.SendBatchAsync(
            [new OutboundMessage("orders", headers, "x"u8.ToArray(), "text/plain")],
            TestContext.Current.CancellationToken);
        await entered.Task.WaitAsync(s_guard, TestContext.Current.CancellationToken);

        // Act
        await bus.StopAsync(CancellationToken.None).WaitAsync(s_guard, TestContext.Current.CancellationToken);
        await Task.Delay(s_settlementBudget * 4, TestContext.Current.CancellationToken);
        int heldAfterStop = adapter.InFlight.Count;
        await provider.DisposeAsync().AsTask().WaitAsync(s_guard, TestContext.Current.CancellationToken);

        // Assert — the handler could still settle its message after the stop, until the transport was disposed.
        heldAfterStop.Should().Be(1);
        using var timeout = new CancellationTokenSource(s_guard);
        while (adapter.InFlight.Count != 0)
            await Task.Delay(1, timeout.Token);
    }

    private static ServiceProvider NewProvider(TaskCompletionSource entered, bool ordered)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(entered);
        services.AddTransient<HungConsumer>();
        services.AddBareWireJsonSerializer();
        services.AddSingleton(new BusShutdownOptions
        {
            DrainTimeout = TimeSpan.FromMilliseconds(200),
            InterruptedHandlerGrace = TimeSpan.FromMilliseconds(100),
        });
        services.AddBareWireInMemory(transport =>
        {
            transport.ConfigureTopology(t => t.DeclareQueue("orders"));
            transport.ReceiveEndpoint("orders", e =>
            {
                if (ordered)
                    e.OrderedBy(o => o.ByHeader("key").Strategy(ConsumerOrderingStrategy.LocalPartitioned));
                e.RawConsumer<HungConsumer>();
            });
        });
        services.AddBareWire(_ => { });
        return services.BuildServiceProvider();
    }

    private sealed class HungConsumer(TaskCompletionSource entered) : IRawConsumer
    {
        public Task ConsumeAsync(RawConsumeContext context)
        {
            entered.TrySetResult();
            return Task.Delay(Timeout.InfiniteTimeSpan, CancellationToken.None);
        }
    }
}
