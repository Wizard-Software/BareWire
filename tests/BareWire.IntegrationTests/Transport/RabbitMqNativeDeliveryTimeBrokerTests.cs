using System.Diagnostics;
using System.Globalization;
using System.Text;
using AwesomeAssertions;
using BareWire.Transport.RabbitMQ.Internal;
using RabbitMQ.Client;
using RabbitMQ.Client.Exceptions;
using Xunit;

namespace BareWire.IntegrationTests.Transport;

/// <summary>
/// Characterises the RabbitMQ 4.4 <c>x-opt-delivery-time</c> behaviour with the raw client (no BareWire bus):
/// the version, a short hold, the head-of-queue behaviour and the longest delay the broker accepts.
/// </summary>
[Collection(RabbitMqNativeDeliveryTimeIsolation.Name)]
public sealed class RabbitMqNativeDeliveryTimeBrokerTests(AspireFixture fixture, ITestOutputHelper output)
{
    private const string DeliveryTimeHeader = "x-opt-delivery-time";

    private static readonly TimeSpan TestBudget = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan CleanupBudget = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(200);

    [Fact]
    public async Task Broker_Version_IsAtLeast44()
    {
        string cs = await fixture.GetRabbitMq44ConnectionStringAsync(TestContext.Current.CancellationToken);
        await using IConnection connection = await OpenAsync(cs, TestContext.Current.CancellationToken);

        Version? version = RabbitMqBrokerVersion.Read(connection.ServerProperties);
        output.WriteLine($"broker version: {version}");

        version.Should().NotBeNull();
        version!.Should().BeGreaterThanOrEqualTo(new Version(4, 4));
    }

    [Fact]
    public async Task DeliveryTime_ShortDelay_IsHeldUntilDueThenDelivered()
    {
        string cs = await fixture.GetRabbitMq44ConnectionStringAsync(TestContext.Current.CancellationToken);
        using var cts = new CancellationTokenSource(TestBudget);
        CancellationToken ct = cts.Token;
        string queue = NewQueueName();

        await using IConnection connection = await OpenAsync(cs, ct);
        try
        {
            await using IChannel channel = await CreateConfirmChannelAsync(connection, ct);
            await DeclareQuorumQueueAsync(channel, queue, ct);

            long due = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + 5_000;
            long publishedAt = Stopwatch.GetTimestamp();
            await PublishAsync(channel, queue, "delayed", due, ct);

            // Held: nothing is deliverable during the first 3 s (5 s delay, 2 s margin for clock skew).
            while (Stopwatch.GetElapsedTime(publishedAt) < TimeSpan.FromSeconds(3))
            {
                (await channel.BasicGetAsync(queue, autoAck: true, ct)).Should().BeNull();
                await Task.Delay(PollInterval, ct);
            }

            // Then delivered once due, bounded by the test token.
            BasicGetResult? result = null;
            while (result is null)
            {
                result = await channel.BasicGetAsync(queue, autoAck: true, ct);
                if (result is null)
                {
                    await Task.Delay(PollInterval, ct);
                }
            }

            TimeSpan elapsed = Stopwatch.GetElapsedTime(publishedAt);
            Encoding.UTF8.GetString(result.Body.Span).Should().Be("delayed");
            elapsed.Should().BeGreaterThanOrEqualTo(TimeSpan.FromSeconds(3));
        }
        finally
        {
            await DeleteQueueAsync(connection, queue);
        }
    }

    [Fact]
    public async Task DeliveryTime_FarFutureAtHead_DoesNotBlockLaterReadyMessage()
    {
        string cs = await fixture.GetRabbitMq44ConnectionStringAsync(TestContext.Current.CancellationToken);
        using var cts = new CancellationTokenSource(TestBudget);
        CancellationToken ct = cts.Token;
        string queue = NewQueueName();

        await using IConnection connection = await OpenAsync(cs, ct);
        try
        {
            await using IChannel channel = await CreateConfirmChannelAsync(connection, ct);
            await DeclareQuorumQueueAsync(channel, queue, ct);

            long farFuture = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + 3_600_000;
            await PublishAsync(channel, queue, "A", farFuture, ct);
            await PublishAsync(channel, queue, "B", null, ct);

            var received = new List<string>();
            long started = Stopwatch.GetTimestamp();
            while (!received.Contains("B") && Stopwatch.GetElapsedTime(started) < TimeSpan.FromSeconds(10))
            {
                BasicGetResult? result = await channel.BasicGetAsync(queue, autoAck: true, ct);
                if (result is null)
                {
                    await Task.Delay(PollInterval, ct);
                }
                else
                {
                    received.Add(Encoding.UTF8.GetString(result.Body.Span));
                }
            }

            received.Should().Contain("B");
            received.Should().NotContain("A");
        }
        finally
        {
            await DeleteQueueAsync(connection, queue);
        }
    }

    [Fact]
    public async Task DeliveryTime_LongDelays_AreConfirmedAndNotDeliveredEarly_Measurement()
    {
        // Rungs ascending; the top rung is 60 s below 2^32 - 1 ms (clock-skew margin).
        long[] rungs =
        [
            4L * 3_600_000,
            24L * 3_600_000,
            7L * 24 * 3_600_000,
            int.MaxValue,
            uint.MaxValue - 60_000L,
        ];

        string cs = await fixture.GetRabbitMq44ConnectionStringAsync(TestContext.Current.CancellationToken);
        using var cts = new CancellationTokenSource(TestBudget);
        CancellationToken ct = cts.Token;
        string queue = NewQueueName();

        await using IConnection connection = await OpenAsync(cs, ct);
        try
        {
            Version? version = RabbitMqBrokerVersion.Read(connection.ServerProperties);
            int accepted = 0;
            string stopReason = "none";

            await using (IChannel channel = await CreateConfirmChannelAsync(connection, ct))
            {
                await DeclareQuorumQueueAsync(channel, queue, ct);

                for (int i = 0; i < rungs.Length; i++)
                {
                    long due = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + rungs[i];
                    try
                    {
                        await PublishAsync(channel, queue, i.ToString(CultureInfo.InvariantCulture), due, ct);
                        accepted++;
                    }
                    catch (PublishException ex)
                    {
                        stopReason = $"{nameof(PublishException)} (IsReturn={ex.IsReturn}) at rung {rungs[i]} ms";
                        break;
                    }
                    catch (AlreadyClosedException ex)
                    {
                        stopReason = $"{ex.GetType().Name} at rung {rungs[i]} ms";
                        break;
                    }
                    catch (OperationInterruptedException ex)
                    {
                        stopReason = $"{ex.GetType().Name} at rung {rungs[i]} ms";
                        break;
                    }
                    catch (OperationCanceledException ex)
                    {
                        stopReason = $"{ex.GetType().Name} at rung {rungs[i]} ms";
                        break;
                    }
                }
            }

            // Sentinel on a fresh channel: proves the queue is reachable, so an empty get below means "held".
            int earliestEarly = int.MaxValue;
            await using (IChannel fresh = await CreateConfirmChannelAsync(connection, ct))
            {
                await PublishAsync(fresh, queue, "S", null, ct);

                bool sentinelSeen = false;
                long started = Stopwatch.GetTimestamp();
                while (!sentinelSeen && Stopwatch.GetElapsedTime(started) < TimeSpan.FromSeconds(10))
                {
                    BasicGetResult? result = await fresh.BasicGetAsync(queue, autoAck: true, ct);
                    if (result is null)
                    {
                        await Task.Delay(PollInterval, ct);
                    }
                    else
                    {
                        sentinelSeen = Observe(result, ref earliestEarly);
                    }
                }

                sentinelSeen.Should().BeTrue("the sentinel proves the queue is reachable");

                // Observation window: no accepted rung may be delivered.
                long window = Stopwatch.GetTimestamp();
                while (Stopwatch.GetElapsedTime(window) < TimeSpan.FromSeconds(3))
                {
                    BasicGetResult? result = await fresh.BasicGetAsync(queue, autoAck: true, ct);
                    if (result is null)
                    {
                        await Task.Delay(PollInterval, ct);
                    }
                    else
                    {
                        Observe(result, ref earliestEarly);
                    }
                }

                // Diagnostic only: delayed messages may not be counted as ready on 4.4.
                QueueDeclareOk passive = await fresh.QueueDeclarePassiveAsync(queue, ct);
                output.WriteLine($"passive message count: {passive.MessageCount}");
            }

            int lastAcceptedIndex = Math.Min(accepted, earliestEarly) - 1;
            long lastAccepted = lastAcceptedIndex >= 0 ? rungs[lastAcceptedIndex] : 0;

            output.WriteLine($"ladder stop reason: {stopReason}");
            output.WriteLine($"max delay confirmed and not delivered early: {lastAccepted} ms on broker {version}");

            lastAccepted.Should().Be(4_294_907_295L);
        }
        finally
        {
            await DeleteQueueAsync(connection, queue);
        }
    }

    // Records a rung delivered early (body = rung index); returns true when the message is the sentinel.
    private static bool Observe(BasicGetResult result, ref int earliestEarly)
    {
        string body = Encoding.UTF8.GetString(result.Body.Span);
        if (body == "S")
        {
            return true;
        }

        if (int.TryParse(body, NumberStyles.None, CultureInfo.InvariantCulture, out int index))
        {
            earliestEarly = Math.Min(earliestEarly, index);
        }

        return false;
    }

    private static string NewQueueName() => $"bw-native-dt-{Guid.NewGuid():N}";

    private static async Task<IConnection> OpenAsync(string connectionString, CancellationToken ct)
    {
        var factory = new ConnectionFactory
        {
            Uri = new Uri(connectionString),
            AutomaticRecoveryEnabled = false,
        };

        return await factory.CreateConnectionAsync(ct);
    }

    private static Task<IChannel> CreateConfirmChannelAsync(IConnection connection, CancellationToken ct) =>
        connection.CreateChannelAsync(
            new CreateChannelOptions(
                publisherConfirmationsEnabled: true,
                publisherConfirmationTrackingEnabled: true),
            ct);

    private static async Task DeclareQuorumQueueAsync(IChannel channel, string queue, CancellationToken ct) =>
        await channel.QueueDeclareAsync(
            queue,
            durable: true,
            exclusive: false,
            autoDelete: false,
            arguments: new Dictionary<string, object?>
            {
                ["x-queue-type"] = "quorum",
                ["x-overflow"] = "reject-publish",
            },
            cancellationToken: ct);

    // Mandatory publish to the default exchange; with tracking on, a nack or a return surfaces as PublishException.
    private static async Task PublishAsync(
        IChannel channel,
        string queue,
        string body,
        long? deliveryTimeUnixMs,
        CancellationToken ct)
    {
        var properties = new BasicProperties { DeliveryMode = DeliveryModes.Persistent };
        if (deliveryTimeUnixMs is { } due)
        {
            properties.Headers = new Dictionary<string, object?> { [DeliveryTimeHeader] = due };
        }

        await channel.BasicPublishAsync(
            exchange: string.Empty,
            routingKey: queue,
            mandatory: true,
            basicProperties: properties,
            body: Encoding.UTF8.GetBytes(body),
            cancellationToken: ct);
    }

    // Best effort on a fresh channel with its own bound; never masks the test outcome and never prints the
    // exception message (it can carry the broker address).
    private async Task DeleteQueueAsync(IConnection connection, string queue)
    {
        try
        {
            using var cleanup = new CancellationTokenSource(CleanupBudget);
            await using IChannel channel = await connection.CreateChannelAsync(cancellationToken: cleanup.Token);
            await channel.QueueDeleteAsync(queue, cancellationToken: cleanup.Token);
        }
        catch (AlreadyClosedException ex)
        {
            output.WriteLine($"queue cleanup skipped: {ex.GetType().Name}");
        }
        catch (OperationInterruptedException ex)
        {
            output.WriteLine($"queue cleanup skipped: {ex.GetType().Name}");
        }
        catch (OperationCanceledException ex)
        {
            output.WriteLine($"queue cleanup skipped: {ex.GetType().Name}");
        }
    }
}
