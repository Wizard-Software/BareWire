using System.Diagnostics;
using AwesomeAssertions;
using BareWire.Abstractions.Exceptions;
using BareWire.Serialization;
using BareWire.Serialization.Json;
using BareWire.Transport.RabbitMQ;
using BareWire.Transport.RabbitMQ.Internal;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using RabbitMQ.Client;
using Xunit;
using SingleDeserializerResolver = BareWire.Serialization.SingleDeserializerResolver;

namespace BareWire.IntegrationTests.Transport;

/// <summary>
/// Measures, on a real RabbitMQ broker, what a broker-wide memory alarm (<c>connection.blocked</c>) does to the
/// adapter and the bus: consume acknowledgements keep flowing on the separate consume connection, a consumer that
/// publishes through the bus stalls its sequential endpoint once the bounded outgoing channel is full, a delayed
/// redelivery copy ends in a Nack with requeue, and a bus batch started on an already blocked publish connection
/// waits for the unblock and is then delivered, without being dropped. The tests own their collection and broker;
/// every test resets the alarm on disposal.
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

    [Fact(Timeout = 300_000)]
    public async Task BusBatch_WhenPublishConnectionAlreadyBlocked_IsDeliveredAfterUnblock()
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

        await bus.Bus.PublishAsync(new CbSideEvent("t4"), ct);

        // The publisher must wait, not retry: a failed attempt would log a retry about one channel-open timeout
        // (20 s) after the publish, and an exhausted batch would be dropped. Hold the alarm well past that.
        bool dropped = await logs.WaitForAsync(
            e => e.Level == LogLevel.Error
                && e.Message.StartsWith("Publisher dropped a batch", StringComparison.Ordinal),
            TimeSpan.FromSeconds(75),
            ct);
        uint sideWhileBlocked = await inspector.ReadyCountAsync(side, ct);

        await alarm.DisableAsync(ct);
        bool delivered = await inspector.WaitForReadyAsync(side, count => count >= 1, TimeSpan.FromSeconds(60), ct);
        uint sideAfterUnblock = await inspector.ReadyCountAsync(side, ct);

        IReadOnlyList<CbLogEntry> entries = logs.Entries;
        CbLogEntry[] retries =
        [
            .. entries.Where(e => e.Message.StartsWith("Publisher batch send failed", StringComparison.Ordinal)),
        ];
        // The harness captures Warning and above, so only the blocked transition is visible here.
        CbLogEntry[] blockedWarnings =
        [
            .. entries.Where(e => e.Level == LogLevel.Warning
                && e.Message.StartsWith("The broker blocked the RabbitMQ publish connection", StringComparison.Ordinal)),
        ];

        output.WriteLine(
            $"Blocked-connection batch: dropLogged={dropped} retries={retries.Length} "
            + $"sideQueueWhileBlocked={sideWhileBlocked} delivered={delivered} sideQueueAfterUnblock={sideAfterUnblock} "
            + $"blockedWarnings={blockedWarnings.Length}");

        entries.Should().NotContain(
            e => e.Message.Contains("is a classic queue", StringComparison.Ordinal),
            "the source queue is a quorum queue, so no classic-queue warning is expected");

        dropped.Should().BeFalse("a blocked publish connection is flow control, so the batch is not dropped");
        retries.Should().BeEmpty("waiting for the unblock does not consume send attempts");
        sideWhileBlocked.Should().Be(0u, "nothing reaches the broker while the publish connection is blocked");
        blockedWarnings.Should().ContainSingle("the block is logged once, with the broker's reason")
            .Which.Message.Should().Contain("low on memory");
        delivered.Should().BeTrue("the batch is published once the alarm is cleared");
        sideAfterUnblock.Should().Be(1u, "the batch is delivered exactly once after the unblock");
    }

    [Fact(Timeout = 180_000)]
    public async Task RequestClient_WhenBrokerBlocksItsConnection_EndsEveryRequestAtItsTimeout()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var uri = new Uri(fixture.GetRabbitMqConnectionString());
        TimeSpan defaultTimeout = TimeSpan.FromSeconds(3);
        TimeSpan callTimeout = TimeSpan.FromSeconds(2);

        // Far below the 20 s RabbitMQ.Client itself waits for the broker, with room for a slow machine.
        TimeSpan atMost = TimeSpan.FromSeconds(10);

        var factory = new ConnectionFactory { Uri = uri, AutomaticRecoveryEnabled = false };
        await using IConnection connection = await factory.CreateConnectionAsync(ct);
        string vhost = uri.AbsolutePath.TrimStart('/');
        await using var client = new RabbitMqRequestClient<CbPing>(
            connection,
            new SystemTextJsonSerializer(),
            new SingleDeserializerResolver(new SystemTextJsonRawDeserializer()),
            NullLogger.Instance,
            targetExchange: string.Empty,
            routingKey: $"cb-request-{Guid.NewGuid():N}",
            defaultTimeout,
            uri,
            vhost.Length == 0 ? null : vhost);
        await client.InitializeAsync(ct);

        await using BrokerMemoryAlarm alarm = await BrokerMemoryAlarm.CreateAsync(
            fixture.GetRabbitMqConnectionString(), output, ct);
        await alarm.EnableAsync(ct);

        // The first publish makes the broker block the connection, so its confirm never arrives.
        long started = Stopwatch.GetTimestamp();
        Func<Task> waitingForConfirm = () => client.GetResponseAsync<CbEcho>(new CbPing("q1"), ct);
        (await waitingForConfirm.Should().ThrowAsync<RequestTimeoutException>())
            .Which.Timeout.Should().Be(defaultTimeout);
        TimeSpan confirmElapsed = Stopwatch.GetElapsedTime(started);

        // The connection is blocked now, so not even a channel can be opened.
        started = Stopwatch.GetTimestamp();
        Func<Task> waitingForChannel = () => client.GetResponseAsync<CbEcho>(new CbPing("q2"), callTimeout, ct);
        (await waitingForChannel.Should().ThrowAsync<RequestTimeoutException>())
            .Which.Timeout.Should().Be(callTimeout);
        TimeSpan openElapsed = Stopwatch.GetElapsedTime(started);

        // A timeout longer than the patience of RabbitMQ.Client: a transport error, not a cancellation.
        Func<Task> clientGivesUp = () => client.GetResponseAsync<CbEcho>(
            new CbPing("q3"), TimeSpan.FromSeconds(60), ct);
        (await clientGivesUp.Should().ThrowAsync<BareWireTransportException>())
            .Which.Should().NotBeOfType<RequestTimeoutException>();

        output.WriteLine($"Waiting for the confirm: {confirmElapsed}; waiting for the channel: {openElapsed}");
        confirmElapsed.Should().BeLessThan(atMost);
        openElapsed.Should().BeLessThan(atMost);

        await alarm.DisableAsync(ct);
    }
}
