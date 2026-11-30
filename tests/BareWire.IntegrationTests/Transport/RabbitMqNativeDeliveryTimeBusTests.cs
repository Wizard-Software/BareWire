using System.Diagnostics;
using System.Text;
using AwesomeAssertions;
using BareWire.Abstractions;
using BareWire.Abstractions.Configuration;
using BareWire.Abstractions.Topology;
using BareWire.Observability;
using BareWire.Serialization.Json;
using BareWire.Transport.RabbitMQ;
using BareWire.Transport.RabbitMQ.Topology;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using RabbitMQ.Client;
using RabbitMQ.Client.Exceptions;
using Xunit;

#pragma warning disable BWEXP0043 // The native delivery-time strategy is experimental.

namespace BareWire.IntegrationTests.Transport;

/// <summary>
/// End-to-end proof of the native delivery-time strategy through a real bus on RabbitMQ 4.4: a consumer fails on
/// its first delivery, the copy is held by the broker on the endpoint queue itself and arrives after the interval,
/// and no level queue is ever created.
/// </summary>
[Collection(RabbitMqNativeDeliveryTimeIsolation.Name)]
public sealed class RabbitMqNativeDeliveryTimeBusTests(AspireFixture fixture, ITestOutputHelper output)
{
    private const string CountHeader = "BW-DelayedRedeliveryCount";

    private static readonly TimeSpan TestBudget = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan CleanupBudget = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(5);

    [Fact]
    public async Task Bus_NativeStrategy_RedeliversAfterDelayWithoutLevelQueue()
    {
        string cs = await fixture.GetRabbitMq44ConnectionStringAsync(TestContext.Current.CancellationToken);
        using var cts = new CancellationTokenSource(TestBudget);
        CancellationToken ct = cts.Token;
        string queue = $"bw-native-e2e-{Guid.NewGuid():N}";
        string levelQueue = $"{queue}.delayed-redelivery.5s";

        var probe = new NativeDeliveryTimeProbe();
        var services = new ServiceCollection();
        services.AddLogging(b => b.SetMinimumLevel(LogLevel.Warning));
        services.AddMetrics();
        services.AddSingleton(probe);
        services.AddTransient<FailingOnceNativeConsumer>();
        services.AddBareWireJsonSerializer();
        services.AddBareWireRabbitMq(rmq =>
        {
            rmq.Host(cs);
            rmq.ConfigureTopology(t =>
            {
                t.DeclareQueue(queue, durable: true, autoDelete: false, q => q.SetQueueType(QueueType.Quorum));
                t.DeclareDelayedRedelivery(queue, d => d
                    .Strategy(RabbitMqDelayedRedeliveryStrategy.NativeDeliveryTime)
                    .Intervals(Interval));
            });
            rmq.ReceiveEndpoint(queue, e =>
            {
                e.UseDelayedRedelivery(d => d.Intervals(Interval));
                e.Consumer<FailingOnceNativeConsumer, NativeProbeMessage>();
            });
        });
        services.AddBareWire(_ => { });
        services.AddBareWireObservability(o => o.EnableOpenTelemetry = false);

        ServiceProvider provider = services.BuildServiceProvider();
        IBusControl bus = provider.GetRequiredService<IBusControl>();
        IConnection? publisher = null;
        bool started = false;

        try
        {
            await bus.StartAsync(ct);
            started = true;

            publisher = await OpenAsync(cs, ct);
            await using (IChannel channel = await publisher.CreateChannelAsync(
                new CreateChannelOptions(
                    publisherConfirmationsEnabled: true,
                    publisherConfirmationTrackingEnabled: true),
                ct))
            {
                var properties = new BasicProperties
                {
                    ContentType = "application/json",
                    Type = nameof(NativeProbeMessage),
                    DeliveryMode = DeliveryModes.Persistent,
                };

                await channel.BasicPublishAsync(
                    exchange: string.Empty,
                    routingKey: queue,
                    mandatory: true,
                    basicProperties: properties,
                    body: Encoding.UTF8.GetBytes($$"""{"Id":"{{Guid.NewGuid():N}}"}"""),
                    cancellationToken: ct);
            }

            await probe.SecondDelivery.WaitAsync(ct);

            probe.Attempts.Should().Be(2);
            probe.SecondDeliveryCount.Should().Be("1");
            TimeSpan elapsed = probe.ElapsedBetweenDeliveries;
            output.WriteLine($"elapsed between deliveries: {elapsed.TotalSeconds:F2} s (interval {Interval.TotalSeconds:F0} s)");
            elapsed.Should().BeGreaterThanOrEqualTo(TimeSpan.FromSeconds(3));

            // A 404 closes the channel, so the passive declare runs on a separate, disposable one.
            await using IChannel probeChannel = await publisher.CreateChannelAsync(cancellationToken: ct);
            Func<Task> passive = () => probeChannel.QueueDeclarePassiveAsync(levelQueue, ct);
            (await passive.Should().ThrowAsync<OperationInterruptedException>())
                .Which.ShutdownReason!.ReplyCode.Should().Be(404);
        }
        finally
        {
            if (started)
            {
                await StopQuietlyAsync(bus);
            }

            await DisposeQuietlyAsync(publisher);
            await provider.DisposeAsync();
            await DeleteQueueAsync(cs, queue);
        }
    }

    private static async Task<IConnection> OpenAsync(string connectionString, CancellationToken ct)
    {
        var factory = new ConnectionFactory
        {
            Uri = new Uri(connectionString),
            AutomaticRecoveryEnabled = false,
        };

        return await factory.CreateConnectionAsync(ct);
    }

    private async Task StopQuietlyAsync(IBusControl bus)
    {
        try
        {
            using var stop = new CancellationTokenSource(CleanupBudget);
            await bus.StopAsync(stop.Token);
        }
        catch (OperationCanceledException ex)
        {
            output.WriteLine($"bus stop skipped: {ex.GetType().Name}");
        }
        catch (Exception ex)
        {
            output.WriteLine($"bus stop failed: {ex.GetType().Name}");
        }
    }

    private async Task DisposeQuietlyAsync(IConnection? connection)
    {
        if (connection is null)
        {
            return;
        }

        try
        {
            await connection.DisposeAsync();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            output.WriteLine($"publisher connection dispose failed: {ex.GetType().Name}");
        }
    }

    // Best effort on a fresh connection with its own bound; never masks the test outcome and never prints the
    // exception message (it can carry the broker address).
    private async Task DeleteQueueAsync(string connectionString, string queue)
    {
        using var cleanup = new CancellationTokenSource(CleanupBudget);
        try
        {
            await using IConnection connection = await OpenAsync(connectionString, cleanup.Token);
            await using IChannel channel = await connection.CreateChannelAsync(cancellationToken: cleanup.Token);
            await channel.QueueDeleteAsync(queue, cancellationToken: cleanup.Token);
        }
        catch (OperationCanceledException ex)
        {
            output.WriteLine($"queue cleanup skipped: {ex.GetType().Name}");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            output.WriteLine($"queue cleanup skipped: {ex.GetType().Name}");
        }
    }
}

/// <summary>The message the native-strategy end-to-end test publishes.</summary>
/// <param name="Id">A unique identifier of the message.</param>
internal sealed record NativeProbeMessage(string Id);

/// <summary>Records delivery timestamps of the failing-once consumer and signals the second delivery.</summary>
internal sealed class NativeDeliveryTimeProbe
{
    private readonly TaskCompletionSource _second = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private long _firstAt;
    private long _secondAt;
    private int _attempts;

    /// <summary>Completes when the second delivery has been recorded.</summary>
    public Task SecondDelivery => _second.Task;

    /// <summary>The number of deliveries recorded so far.</summary>
    public int Attempts => Volatile.Read(ref _attempts);

    /// <summary>The <c>BW-DelayedRedeliveryCount</c> header of the second delivery, or null.</summary>
    public string? SecondDeliveryCount { get; private set; }

    /// <summary>The time between the first and the second delivery.</summary>
    public TimeSpan ElapsedBetweenDeliveries => Stopwatch.GetElapsedTime(_firstAt, _secondAt);

    /// <summary>Records a delivery and returns its 1-based attempt number.</summary>
    public int Record(IReadOnlyDictionary<string, string> headers)
    {
        int attempt = Interlocked.Increment(ref _attempts);
        long now = Stopwatch.GetTimestamp();
        if (attempt == 1)
        {
            _firstAt = now;
        }
        else if (attempt == 2)
        {
            _secondAt = now;
            headers.TryGetValue("BW-DelayedRedeliveryCount", out string? count);
            SecondDeliveryCount = count;
            _second.TrySetResult();
        }

        return attempt;
    }
}

/// <summary>Throws on its first delivery and succeeds afterwards.</summary>
internal sealed class FailingOnceNativeConsumer(NativeDeliveryTimeProbe probe) : IConsumer<NativeProbeMessage>
{
    /// <inheritdoc />
    public Task ConsumeAsync(ConsumeContext<NativeProbeMessage> context)
    {
        ArgumentNullException.ThrowIfNull(context);

        if (probe.Record(context.Headers) == 1)
        {
            throw new InvalidOperationException("Simulated first-attempt failure (test fault).");
        }

        return Task.CompletedTask;
    }
}
