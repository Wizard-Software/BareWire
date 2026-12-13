using System.Text.Json;
using BareWire.Abstractions;
using BareWire.Abstractions.Configuration;
using BareWire.Abstractions.Transport;
using BareWire.Serialization.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace BareWire.IntegrationTests.Transport;

/// <summary>The message of the late handler scenario.</summary>
public sealed record LateHandlerMessage(string Id);

/// <summary>
/// Scenario shared by the late handler tests of all transports: the bus is stopped while the only handler runs, and
/// the handler ends seven seconds later, which is past the fixed five seconds a settlement used to be accepted for
/// after a stop, and within the default drain time of the bus.
/// </summary>
internal static class LateHandlerShutdownScenario
{
    private const string OrderingKeyHeader = "late-key";
    private static readonly TimeSpan HandlerTimeAfterStop = TimeSpan.FromSeconds(7);

    internal static OutboundMessage NewMessage(string destination) => new(
        routingKey: destination,
        headers: new Dictionary<string, string>
        {
            ["BW-Exchange"] = string.Empty,
            [OrderingKeyHeader] = "k-1",
        },
        body: JsonSerializer.SerializeToUtf8Bytes(new LateHandlerMessage("m-1")),
        contentType: "application/json");

    internal static void ConfigureEndpoint(IReceiveEndpointConfigurator endpoint, bool ordered)
    {
        if (ordered)
        {
            endpoint.OrderedBy(o => o
                .ByHeader(OrderingKeyHeader)
                .Strategy(ConsumerOrderingStrategy.LocalPartitioned)
                .Concurrency(4));
        }

        endpoint.Consumer<LateConsumer, LateHandlerMessage>();
    }

    /// <summary>
    /// Starts a bus, stops it while the handler runs, and disposes it once the stop has ended. Returns how many times
    /// the handler was started.
    /// </summary>
    internal static async Task<int> RunAsync(Action<IServiceCollection> addTransport, CancellationToken ct)
    {
        var state = new HandlerState();
        using IHost host = Host.CreateDefaultBuilder()
            .ConfigureLogging(logging => logging.SetMinimumLevel(LogLevel.Warning))
            .ConfigureServices(services =>
            {
                services.AddSingleton(state);
                services.AddTransient<LateConsumer>();
                services.AddBareWireJsonSerializer();
                addTransport(services);
                services.AddBareWire(_ => { });
            })
            .Build();

        await host.StartAsync(ct);
        await state.Entered.Task.WaitAsync(TimeSpan.FromSeconds(45), ct);
        Task stop = host.StopAsync(CancellationToken.None);
        await Task.Delay(HandlerTimeAfterStop, ct);
        state.Release.SetResult();
        await stop.WaitAsync(TimeSpan.FromSeconds(30), ct);
        return state.Invocations;
    }

    internal sealed class HandlerState
    {
        private int _invocations;

        internal int Invocations => Volatile.Read(ref _invocations);

        internal TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal Task RunAsync()
        {
            Interlocked.Increment(ref _invocations);
            Entered.TrySetResult();
            return Release.Task;
        }
    }

    /// <summary>Ignores its cancellation token, like a handler that is past its point of no return.</summary>
    internal sealed class LateConsumer(HandlerState state) : IConsumer<LateHandlerMessage>
    {
        public Task ConsumeAsync(ConsumeContext<LateHandlerMessage> context) => state.RunAsync();
    }
}
