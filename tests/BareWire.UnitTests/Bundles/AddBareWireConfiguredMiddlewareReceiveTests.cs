using AwesomeAssertions;
using BareWire.Abstractions;
using BareWire.Abstractions.Configuration;
using BareWire.Abstractions.Pipeline;
using BareWire.Abstractions.Topology;
using BareWire.InMemory;
using BareWire.Serialization.Json;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace BareWire.UnitTests.Bundles;

/// <summary>
/// End-to-end DI wiring of <see cref="IBusConfigurator.AddMiddleware{T}"/>: a real bus built from the service
/// collection with the in-memory transport must run the configured middleware for a received message.
/// </summary>
public sealed class AddBareWireConfiguredMiddlewareReceiveTests
{
    private sealed record Ping(int Id);

    private sealed class Probe
    {
        public List<string> Events { get; } = [];

        public TaskCompletionSource Consumed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private sealed class RecordingMiddleware(Probe probe) : IMessageMiddleware
    {
        public Task InvokeAsync(MessageContext context, NextMiddleware nextMiddleware)
        {
            lock (probe.Events)
            {
                probe.Events.Add("middleware");
            }

            return nextMiddleware(context);
        }
    }

    private sealed class PingConsumer(Probe probe) : IConsumer<Ping>
    {
        public Task ConsumeAsync(ConsumeContext<Ping> context)
        {
            lock (probe.Events)
            {
                probe.Events.Add("consumer");
            }

            probe.Consumed.TrySetResult();
            return Task.CompletedTask;
        }
    }

    [Fact]
    public async Task Receive_WhenMiddlewareAddedThroughBusConfigurator_RunsItBeforeTheConsumer()
    {
        Probe probe = new();
        ServiceCollection services = new();
        services.AddLogging();
        services.AddBareWireJsonSerializer();
        services.AddSingleton(probe);
        services.AddScoped<PingConsumer>();

        services.AddBareWireWithInMemory(
            t =>
            {
                t.ConfigureTopology(topology =>
                {
                    topology.DeclareExchange("pings", ExchangeType.Fanout);
                    topology.DeclareQueue("ping-queue");
                    topology.BindExchangeToQueue("pings", "ping-queue", string.Empty);
                });
                t.DefaultExchange("pings");
                t.ReceiveEndpoint("ping-queue", e => e.Consumer<PingConsumer, Ping>());
                t.DrainTimeout(TimeSpan.FromSeconds(1));
            },
            bus => bus.AddMiddleware<RecordingMiddleware>());

        await using ServiceProvider sp = services.BuildServiceProvider();
        IBusControl control = sp.GetRequiredService<IBusControl>();
        await control.StartAsync(TestContext.Current.CancellationToken);
        try
        {
            await control.PublishAsync(new Ping(1), TestContext.Current.CancellationToken);
            await probe.Consumed.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        }
        finally
        {
            await control.StopAsync(TestContext.Current.CancellationToken);
        }

        probe.Events.Should().Equal("middleware", "consumer");
    }
}
