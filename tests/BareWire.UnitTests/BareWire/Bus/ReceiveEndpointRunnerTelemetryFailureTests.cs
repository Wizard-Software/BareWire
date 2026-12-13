using System.Buffers;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Threading.Channels;
using AwesomeAssertions;
using BareWire.Abstractions;
using BareWire.Abstractions.Configuration;
using BareWire.Abstractions.Observability;
using BareWire.Abstractions.Serialization;
using BareWire.Abstractions.Transport;
using BareWire.Bus;
using BareWire.FlowControl;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace BareWire.UnitTests.Core.Bus;

/// <summary>
/// Metrics, spans and logs are side effects of consuming: when one of them throws, the outcome of the consumer still
/// decides the settlement and the endpoint keeps consuming.
/// </summary>
public sealed class ReceiveEndpointRunnerTelemetryFailureTests
{
    private const int Messages = 2;

    public static MatrixTheoryData<string, bool> FailuresOfASuccessfulConsume => new(
        ["StartConsumeActivity", "Consumed", "StopActivity", "All"], [false, true]);

    public static MatrixTheoryData<string, bool> FailuresOfAFailedConsume => new(["Failed", "All"], [false, true]);

    public static MatrixTheoryData<bool, bool> RecoversAndOrdered => new([false, true], [false, true]);

    [Theory]
    [MemberData(nameof(FailuresOfASuccessfulConsume))]
    public async Task RunAsync_MetricThrowsAndConsumerSucceeds_SettlesEveryMessageWithAck(string failOn, bool ordered)
    {
        Scenario scenario = new() { FailedAttempts = 0 };

        SettlementAction[] settlements = await RunAsync(scenario, new FailingInstrumentation(failOn), ordered);

        settlements.Should().Equal(Enumerable.Repeat(SettlementAction.Ack, Messages));
        scenario.Attempts.Should().Be(Messages);
    }

    [Theory]
    [MemberData(nameof(FailuresOfAFailedConsume))]
    public async Task RunAsync_MetricThrowsAndConsumerFails_SettlesEveryMessageWithNack(string failOn, bool ordered)
    {
        Scenario scenario = new() { FailedAttempts = int.MaxValue };

        SettlementAction[] settlements = await RunAsync(scenario, new FailingInstrumentation(failOn), ordered);

        settlements.Should().Equal(Enumerable.Repeat(SettlementAction.Nack, Messages));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RunAsync_RetryMetricThrows_StillRetriesTheMessage(bool ordered)
    {
        Scenario scenario = new() { FailedAttempts = 1 };

        SettlementAction[] settlements = await RunAsync(
            scenario, new FailingInstrumentation("Retried"), ordered, retryCount: 1);

        settlements.Should().Equal(Enumerable.Repeat(SettlementAction.Ack, Messages));
        scenario.Attempts.Should().Be(Messages + 1);
    }

    [Theory]
    [MemberData(nameof(RecoversAndOrdered))]
    public async Task RunAsync_LoggerThrows_RetriesAndSettlesEveryMessage(bool recovers, bool ordered)
    {
        Scenario scenario = new() { FailedAttempts = recovers ? 1 : int.MaxValue };

        SettlementAction[] settlements = await RunAsync(
            scenario, new NullInstrumentation(), ordered, retryCount: 1, new ThrowingLoggerFactory());

        settlements.Should().Equal(
            Enumerable.Repeat(recovers ? SettlementAction.Ack : SettlementAction.Nack, Messages));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RunAsync_ListenerThrowsWhenTheSpanEnds_NextMessageIsNotItsChild(bool ordered)
    {
        Scenario scenario = new() { FailedAttempts = 0 };

        await RunAsync(scenario, new FailingInstrumentation("StopActivity"), ordered);

        scenario.Spans.Should().HaveCount(Messages).And.OnlyContain(
            static span => span != null && span.OperationName == "consume" && span.Parent == null);
    }

    // Sends the messages one after another, so a loop that ended after the first one leaves the second unsettled.
    private static async Task<SettlementAction[]> RunAsync(
        Scenario scenario,
        IBareWireInstrumentation instrumentation,
        bool ordered,
        int retryCount = 0,
        ILoggerFactory? loggerFactory = null)
    {
        loggerFactory ??= NullLoggerFactory.Instance;
        using CancellationTokenSource cts = new(TimeSpan.FromSeconds(10));
        Channel<InboundMessage> inbound = Channel.CreateBounded<InboundMessage>(Messages);
        Channel<SettlementAction> settled = Channel.CreateBounded<SettlementAction>(Messages * 2);
        ITransportAdapter adapter = Substitute.For<ITransportAdapter>();
        adapter.TransportName.Returns("test");
        adapter.ConsumeAsync(Arg.Any<string>(), Arg.Any<FlowControlOptions>(), Arg.Any<CancellationToken>())
            .Returns(call => inbound.Reader.ReadAllAsync(call.ArgAt<CancellationToken>(2)));
        adapter.SettleAsync(Arg.Any<SettlementAction>(), Arg.Any<InboundMessage>(), Arg.Any<CancellationToken>())
            .Returns(call => settled.Writer.WriteAsync(call.ArgAt<SettlementAction>(0)).AsTask());

        ServiceCollection services = new();
        services.AddSingleton(scenario);
        services.AddScoped<ScenarioConsumer>();
        await using ServiceProvider provider = services.BuildServiceProvider();
        ReceiveEndpointRunner runner = new(
            new EndpointBinding
            {
                EndpointName = "orders",
                PrefetchCount = 8,
                ConcurrentMessageLimit = 2,
                RetryCount = retryCount,
                Ordering = ordered ? new KeyOrdering() : null,
                Consumers = [],
                RawConsumers = [typeof(ScenarioConsumer)],
            },
            adapter,
            Substitute.For<IDeserializerResolver>(),
            Substitute.For<IPublishEndpoint>(),
            Substitute.For<ISendEndpointProvider>(),
            provider.GetRequiredService<IServiceScopeFactory>(),
            new FlowController(NullLogger<FlowController>.Instance),
            instrumentation,
            loggerFactory.CreateLogger<ReceiveEndpointRunner>(),
            loggerFactory: loggerFactory);

        Task running = runner.RunAsync(cts.Token);
        List<SettlementAction> settlements = [];
        try
        {
            for (ulong id = 1; id <= Messages; id++)
            {
                await inbound.Writer.WriteAsync(
                    new InboundMessage(
                        id.ToString(CultureInfo.InvariantCulture),
                        new Dictionary<string, string> { ["key"] = "order-1" },
                        ReadOnlySequence<byte>.Empty,
                        id),
                    cts.Token);
                settlements.Add(await settled.Reader.ReadAsync(cts.Token).AsTask().WaitAsync(TimeSpan.FromSeconds(5)));
            }
        }
        catch (TimeoutException)
        {
            // The loop ended or the message was never settled; the assertion reports what is missing.
        }

        await cts.CancelAsync();
        await running.ContinueWith(static _ => { }, TaskScheduler.Default);
        return [.. settlements];
    }

    private sealed class Scenario
    {
        private int _attempts;

        public required int FailedAttempts { get; init; }

        public int Attempts => Volatile.Read(ref _attempts);

        public ConcurrentQueue<Activity?> Spans { get; } = new();

        public int NextAttempt()
        {
            Spans.Enqueue(Activity.Current);
            return Interlocked.Increment(ref _attempts);
        }
    }

    private sealed class ScenarioConsumer(Scenario scenario) : IRawConsumer
    {
        public Task ConsumeAsync(RawConsumeContext context)
            => scenario.NextAttempt() <= scenario.FailedAttempts
                ? throw new InvalidOperationException("consumer failed")
                : Task.CompletedTask;
    }

    private sealed class KeyOrdering : IConsumerOrderingConfiguration
    {
        public string? HeaderName => "key";

        public Delegate? Selector => null;

        public Type? SelectorMessageType => null;

        public bool UseCorrelationId => false;

        public int? Concurrency => null;

        public ConsumerOrderingStrategy Strategy => ConsumerOrderingStrategy.LocalPartitioned;

        public TransportAffinity TransportAffinity => TransportAffinity.None;

        public int MaxDeliveryAttempts => 0;
    }

    private sealed class ThrowingLoggerFactory : ILoggerFactory
    {
        public ILogger CreateLogger(string categoryName) => new ThrowingLogger<object>();

        public void AddProvider(ILoggerProvider provider) { }

        public void Dispose() { }
    }
}
