using System.Diagnostics;
using System.Globalization;
using System.Text.RegularExpressions;
using AwesomeAssertions;
using BareWire.Transport.RabbitMQ.Internal;
using Microsoft.Extensions.Logging;
using Xunit;

namespace BareWire.IntegrationTests.Transport;

/// <summary>
/// Measures, on a real RabbitMQ broker, what a broker-wide memory alarm (<c>connection.blocked</c>) does to the
/// adapter and the bus: consume acknowledgements keep flowing on the separate consume connection, a consumer that
/// publishes through the bus stalls its sequential endpoint once the bounded outgoing channel is full, a delayed
/// redelivery copy ends in a Nack with requeue, and a bus batch started on an already blocked publish connection is
/// dropped after the maximum number of send attempts. The tests own their collection and broker; every test resets
/// the alarm on disposal.
/// </summary>
[Collection(RabbitMqConnectionBlockedIsolation.Name)]
[Trait("Category", "Integration")]
public sealed class RabbitMqConnectionBlockedTests(AspireFixture fixture, ITestOutputHelper output)
{
    [Fact(Timeout = 180_000)]
    public async Task ConsumeAcks_WhenBrokerBlocksPublishConnection_KeepFlowingWhileBusPublishesStall()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string cs = fixture.GetRabbitMqConnectionString();
        string source = $"cb-acks-{Guid.NewGuid():N}";
        string side = $"cb-side-{Guid.NewGuid():N}";
        var scenario = new CbScenario();
        var logs = new CbLogCapture();

        await using CbBus bus = await CbBusFactory.StartAsync(
            cs,
            scenario,
            logs,
            new CbBusOptions(CbEndpointKind.Gated, source, PrefetchCount: 2, SideExchange: side, SideQueue: side),
            ct);
        await using CbInspector inspector = await CbInspector.CreateAsync(cs, ct);
        await using BrokerMemoryAlarm alarm = await BrokerMemoryAlarm.CreateAsync(cs, output, ct);

        for (int i = 0; i < 10; i++)
        {
            await alarm.PublishRawAsync(source, new CbPing($"m{i}"), ct);
        }

        await alarm.EnableAsync(ct);

        Task sidePublishes = Task.Run(
            async () =>
            {
                for (int i = 0; i < 20; i++)
                {
                    await bus.Bus.PublishAsync(new CbSideEvent($"s{i}"), ct);
                }
            },
            ct);

        try
        {
            (bool publishBlocked, string? publishState) = await alarm.WaitForStateAsync(
                "BareWire-publish", s => s == "blocked", TimeSpan.FromSeconds(10), ct);
            publishBlocked.Should().BeTrue(
                "the bus publish connection must be blocked by the broker (last state: {0})", publishState);

            (bool consumeNotBlocked, string? consumeState) = await alarm.WaitForStateAsync(
                "BareWire-consume", s => s != "blocked", TimeSpan.FromSeconds(10), ct);
            output.WriteLine($"Consume connection state: {consumeState}");
            consumeNotBlocked.Should().BeTrue(
                "the consume connection must not be blocked (last state: {0})", consumeState);

            scenario.OpenGate();

            (await scenario.WaitForAsync(s => s.HandledCount == 10, TimeSpan.FromSeconds(20), ct))
                .Should().BeTrue("acks must flow on the consume connection while the publish connection is blocked");
            alarm.IsBlocked.Should().BeTrue();
            (await inspector.ReadyCountAsync(side, ct)).Should().Be(0u, "no bus publication reaches the broker while blocked");

            await alarm.DisableAsync(ct);
            await sidePublishes.WaitAsync(TimeSpan.FromSeconds(30), ct);

            (await inspector.WaitForReadyAsync(side, c => c == 20u, TimeSpan.FromSeconds(30), ct))
                .Should().BeTrue("every stalled bus publication must arrive after the alarm is cleared");
            (await inspector.ReadyCountAsync(source, ct)).Should().Be(0u, "every source delivery was acknowledged");
        }
        finally
        {
            // Observe the background publish loop on every path so a failed assertion never leaves it unobserved.
            try
            {
                await sidePublishes.WaitAsync(TimeSpan.FromSeconds(5), CancellationToken.None);
            }
            catch (Exception ex) when (ex is TimeoutException or OperationCanceledException
                or ObjectDisposedException or InvalidOperationException)
            {
                output.WriteLine($"Side publish loop not observed cleanly: {ex.GetType().Name}");
            }
        }
    }

    [Fact(Timeout = 180_000)]
    public async Task ConsumerPublishingThroughBus_WhenOutgoingChannelFullAndBlocked_StallsSequentialEndpointUntilUnblocked()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string cs = fixture.GetRabbitMqConnectionString();
        string source = $"cb-pub-{Guid.NewGuid():N}";
        string echo = $"cb-echo-{Guid.NewGuid():N}";
        var scenario = new CbScenario();
        var logs = new CbLogCapture();

        await using CbBus bus = await CbBusFactory.StartAsync(
            cs,
            scenario,
            logs,
            new CbBusOptions(
                CbEndpointKind.Republishing,
                source,
                PrefetchCount: 10,
                MaxPendingPublishes: 4,
                EchoExchange: echo,
                EchoQueue: echo),
            ct);
        await using CbInspector inspector = await CbInspector.CreateAsync(cs, ct);
        await using BrokerMemoryAlarm alarm = await BrokerMemoryAlarm.CreateAsync(cs, output, ct);

        for (int i = 0; i < 10; i++)
        {
            await alarm.PublishRawAsync(source, new CbPing($"p{i}"), ct);
        }

        await alarm.EnableAsync(ct);
        scenario.OpenGate();

        // One bounded loop: exactly one handler waits in PublishAsync AND the returned counter stays put for 3 s.
        long loopStart = Stopwatch.GetTimestamp();
        long stableSince = loopStart;
        int lastReturned = -1;
        bool steady = false;
        while (Stopwatch.GetElapsedTime(loopStart) < TimeSpan.FromSeconds(15))
        {
            int returnedNow = scenario.PublishReturnedCount;
            if (scenario.PublishPendingCount != 1 || returnedNow != lastReturned)
            {
                lastReturned = returnedNow;
                stableSince = Stopwatch.GetTimestamp();
            }
            else if (Stopwatch.GetElapsedTime(stableSince) >= TimeSpan.FromSeconds(3))
            {
                steady = true;
                break;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(50), ct);
        }

        steady.Should().BeTrue("one handler must wait in PublishAsync with a steady returned count for 3 s");

        int entered = scenario.EnteredCount;
        int returned = scenario.PublishReturnedCount;
        int pending = scenario.PublishPendingCount;
        int handledWhileBlocked = scenario.HandledCount;
        uint echoWhileBlocked = await inspector.ReadyCountAsync(echo, ct);
        int undispatched = 10 - entered;
        int ackedButUnpublished = handledWhileBlocked - (int)echoWhileBlocked;

        pending.Should().Be(1, "the sequential endpoint stalls behind exactly one handler waiting in PublishAsync");
        returned.Should().BeInRange(5, 9, "one batch in flight plus MaxPendingPublishes, woken after 1..5 writes");
        entered.Should().Be(returned + 1);
        handledWhileBlocked.Should().Be(returned);
        echoWhileBlocked.Should().Be(0u, "no publication reaches the broker while the publish connection is blocked");

        long unblockedAt = Stopwatch.GetTimestamp();
        await alarm.DisableAsync(ct);

        (await scenario.WaitForAsync(s => s.HandledCount == 10, TimeSpan.FromSeconds(30), ct))
            .Should().BeTrue("the stalled handler must resume and the endpoint must drain after the alarm is cleared");
        double drainMs = Stopwatch.GetElapsedTime(unblockedAt).TotalMilliseconds;

        (await inspector.WaitForReadyAsync(echo, c => c == 10u, TimeSpan.FromSeconds(30), ct))
            .Should().BeTrue("every echo must arrive after the alarm is cleared");
        (await inspector.ReadyCountAsync(source, ct)).Should().Be(0u, "every source delivery was acknowledged");

        output.WriteLine(
            $"Blocked-connection measurement: prefetch=10 maxPendingPublishes=4 concurrency=sequential entered={entered} "
            + $"returned={returned} pending={pending} undispatched={undispatched} "
            + $"handledWhileBlocked={handledWhileBlocked} ackedButUnpublished={ackedButUnpublished} "
            + $"echoWhileBlocked={echoWhileBlocked} drainAfterUnblock={drainMs:F0}ms");
    }

    [Fact(Timeout = 180_000)]
    public async Task DelayedRedeliveryRepublish_WhenPublishConnectionBlocked_NacksOriginalOverConsumeConnection()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string cs = fixture.GetRabbitMqConnectionString();
        string source = $"cb-redelivery-{Guid.NewGuid():N}";
        TimeSpan interval = TimeSpan.FromSeconds(10);
        var scenario = new CbScenario();
        var logs = new CbLogCapture();

        await using CbBus bus = await CbBusFactory.StartAsync(
            cs,
            scenario,
            logs,
            new CbBusOptions(
                CbEndpointKind.Failing,
                source,
                PrefetchCount: 1,
                RedeliveryInterval: interval,
                ConfirmTimeout: TimeSpan.FromSeconds(2)),
            ct);
        await using CbInspector inspector = await CbInspector.CreateAsync(cs, ct);
        await using BrokerMemoryAlarm alarm = await BrokerMemoryAlarm.CreateAsync(cs, output, ct);

        await alarm.PublishRawAsync(source, new CbPing("r1"), ct);
        await alarm.EnableAsync(ct);
        scenario.OpenGate();

        (await scenario.WaitForAsync(s => s.Deliveries("r1").Count >= 2, TimeSpan.FromSeconds(30), ct))
            .Should().BeTrue("the ambiguous republish must end in a Nack with requeue on the consume connection");

        CbDelivery second = scenario.Deliveries("r1")[1];
        second.Redelivered.Should().BeTrue("the original returns via Nack(requeue), flagged by the broker");
        (second.DelayedRedeliveryCount ?? 0).Should().Be(0, "a level-one copy would carry the counter");
        alarm.IsBlocked.Should().BeTrue();

        string levelOne = DelayedRedeliveryQueueName.Format(source, interval);
        (await inspector.ReadyCountAsync(levelOne, ct)).Should().Be(0u, "the copy has not been routed to a level queue yet");
        int deliveriesWhileBlocked = scenario.Deliveries("r1").Count;

        scenario.Succeed = true;
        await alarm.DisableAsync(ct);

        (await scenario.WaitForAsync(s => s.HandledCount >= 1, TimeSpan.FromSeconds(60), ct))
            .Should().BeTrue("the message must be handled once the alarm is cleared");

        // Quiet state: nothing ready in the source or the level queue and no new delivery for 15 s (bounded by 90 s).
        long quietStart = Stopwatch.GetTimestamp();
        long lastChange = quietStart;
        int lastCount = scenario.AllDeliveries.Count;
        bool quiet = false;
        while (Stopwatch.GetElapsedTime(quietStart) < TimeSpan.FromSeconds(90))
        {
            int count = scenario.AllDeliveries.Count;
            if (count != lastCount)
            {
                lastCount = count;
                lastChange = Stopwatch.GetTimestamp();
            }
            else if (Stopwatch.GetElapsedTime(lastChange) >= TimeSpan.FromSeconds(15)
                && await inspector.ReadyCountAsync(source, ct) == 0u
                && await inspector.ReadyCountAsync(levelOne, ct) == 0u)
            {
                quiet = true;
                break;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(250), ct);
        }

        quiet.Should().BeTrue("the scenario must settle: queues empty and no new delivery for 15 s");
        scenario.AllDeliveries.Should().OnlyContain(d => d.Id == "r1");

        int handledAfterUnblock = scenario.HandledCount;
        output.WriteLine(
            $"Blocked-connection redelivery: deliveriesWhileBlocked={deliveriesWhileBlocked} handledAfterUnblock={handledAfterUnblock} "
            + $"duplicatesAfterUnblock={handledAfterUnblock - 1}");
    }

    [Fact(Timeout = 700_000)]
    public async Task BusBatch_WhenPublishConnectionAlreadyBlocked_IsDroppedAfterMaxSendAttempts()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string cs = fixture.GetRabbitMqConnectionString();
        string source = $"cb-drop-{Guid.NewGuid():N}";
        string side = $"cb-side4-{Guid.NewGuid():N}";
        var scenario = new CbScenario();
        var logs = new CbLogCapture();

        await using CbBus bus = await CbBusFactory.StartAsync(
            cs,
            scenario,
            logs,
            new CbBusOptions(
                CbEndpointKind.Failing,
                source,
                PrefetchCount: 1,
                SideExchange: side,
                SideQueue: side,
                RedeliveryInterval: TimeSpan.FromSeconds(10),
                ConfirmTimeout: TimeSpan.FromSeconds(2)),
            ct);
        await using CbInspector inspector = await CbInspector.CreateAsync(cs, ct);
        await using BrokerMemoryAlarm alarm = await BrokerMemoryAlarm.CreateAsync(cs, output, ct);

        await alarm.PublishRawAsync(source, new CbPing("r4"), ct);
        await alarm.EnableAsync(ct);
        scenario.OpenGate();

        (await scenario.WaitForAsync(s => s.Deliveries("r4").Count >= 2, TimeSpan.FromSeconds(30), ct))
            .Should().BeTrue("the copy republish must block the publish connection before the bus batch is sent");
        (bool publishBlocked, string? publishState) = await alarm.WaitForStateAsync(
            "BareWire-publish", s => s == "blocked", TimeSpan.FromSeconds(10), ct);
        publishBlocked.Should().BeTrue("the publish connection must be blocked (last state: {0})", publishState);

        long publishedAt = Stopwatch.GetTimestamp();
        await bus.Bus.PublishAsync(new CbSideEvent("t4"), ct);

        bool dropped = await logs.WaitForAsync(
            e => e.Level == LogLevel.Error
                && e.Message.StartsWith("Publisher dropped a batch", StringComparison.Ordinal),
            TimeSpan.FromSeconds(480),
            ct);
        double timeToDrop = Stopwatch.GetElapsedTime(publishedAt).TotalSeconds;

        IReadOnlyList<CbLogEntry> entries = logs.Entries;
        CbLogEntry? dropEntry = entries.FirstOrDefault(
            e => e.Level == LogLevel.Error
                && e.Message.StartsWith("Publisher dropped a batch", StringComparison.Ordinal));
        CbLogEntry[] retries =
        [
            .. entries.Where(e => e.Message.StartsWith("Publisher batch send failed", StringComparison.Ordinal)),
        ];
        int attempts = 0;
        if (dropEntry is not null)
        {
            Match m = Regex.Match(
                dropEntry.Message, @"after (\d+) attempt\(s\)", RegexOptions.CultureInvariant);
            if (m.Success)
            {
                attempts = int.Parse(m.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture);
            }
        }

        string lastException = (retries.Length > 0 ? retries[^1].ExceptionType : null)
            ?? dropEntry?.ExceptionType
            ?? "none";

        await alarm.DisableAsync(ct);
        await Task.Delay(TimeSpan.FromSeconds(10), ct);
        uint sideAfterUnblock = await inspector.ReadyCountAsync(side, ct);

        output.WriteLine(
            $"Blocked-connection batch drop: attempts={attempts} retries={retries.Length} lastException={lastException} "
            + $"timeToDrop={timeToDrop:F0}s sideQueueAfterUnblock={sideAfterUnblock}");

        entries.Should().NotContain(
            e => e.Message.Contains("is a classic queue", StringComparison.Ordinal),
            "the source queue is a quorum queue, so no classic-queue warning is expected");

        // Documents current behaviour: flip when the publisher no longer drops batches on a blocked publish connection.
        dropped.Should().BeTrue("the bus batch is dropped once the send attempts are exhausted");

        // Documents current behaviour: flip when the publisher no longer drops batches on a blocked publish connection.
        attempts.Should().Be(10, "the drop entry reports the exhausted attempt limit");

        // Documents current behaviour: flip when the publisher no longer drops batches on a blocked publish connection.
        retries.Length.Should().Be(9, "every attempt before the last logs a retry");

        // Documents current behaviour: flip when the publisher no longer drops batches on a blocked publish connection.
        sideAfterUnblock.Should().Be(0u, "the dropped batch is lost today");
    }
}
