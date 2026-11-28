using System.Buffers;
using System.Collections.Concurrent;
using System.Threading.Channels;
using AwesomeAssertions;
using BareWire.Abstractions;
using BareWire.Abstractions.Configuration;
using BareWire.Abstractions.Exceptions;
using BareWire.Abstractions.Pipeline;
using BareWire.Abstractions.Serialization;
using BareWire.Abstractions.Transport;
using BareWire.Bus;
using BareWire.DelayedRedelivery;
using BareWire.FlowControl;
using BareWire.UnitTests.Transport;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Xunit;

namespace BareWire.UnitTests.Core.DelayedRedelivery;

/// <summary>
/// Two sequential (ordering off) runners with the delayed redelivery stage whose consumer executions interleave on
/// ONE thread must not share the per-message stage state: each stage invocation gets the context of its own message.
/// </summary>
public sealed class ReceiveEndpointRunnerDelayedRedeliveryThreadStateTests
{
    [Fact]
    public async Task SequentialRunners_InterleavedOnOneThread_StageGetsOwnMessageContext()
    {
        DelayedRedeliveryPolicy policy = BuildPolicy();
        await using Endpoint a = new("endpoint-a", policy);
        await using Endpoint b = new("endpoint-b", policy);
        string idA = Guid.NewGuid().ToString();
        string idB = Guid.NewGuid().ToString();
        await a.WriteAsync(idA);
        await b.WriteAsync(idB);

        // Both loops are started from, and A's failure is delivered on, one dedicated thread: a consumer that awaits
        // an un-gated TaskCompletionSource resumes inline on the thread that completes it, so A's continuation runs
        // on the very thread B just used - the exact situation a [ThreadStatic] terminator state cannot survive.
        Task interleave = Task.Factory.StartNew(
            () =>
            {
                a.Start();
                b.Start();
                if (!a.ConsumerEntered.Wait(TimeSpan.FromSeconds(10)) || !b.ConsumerEntered.Wait(TimeSpan.FromSeconds(10)))
                {
                    throw new TimeoutException("Consumers did not both start.");
                }

                a.Gate.SetException(new InvalidOperationException("consumer-failure"));
            },
            TestContext.Current.CancellationToken,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default);
        await interleave.WaitAsync(TimeSpan.FromSeconds(15), TestContext.Current.CancellationToken);

        await a.Rejected.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);

        string[] messages = [.. a.Logs.Select(static e => e.Message)];
        messages.Should().Contain(m => m.Contains(idA, StringComparison.OrdinalIgnoreCase));
        messages.Should().NotContain(m => m.Contains(idB, StringComparison.OrdinalIgnoreCase));

        b.Gate.SetResult();
    }

    private static DelayedRedeliveryPolicy BuildPolicy()
    {
        DelayedRedeliveryConfigurator configurator = new();
        configurator.Intervals(TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(5));
        return configurator.Build();
    }

    private sealed class GateConsumer(Endpoint endpoint) : IRawConsumer
    {
        public async Task ConsumeAsync(RawConsumeContext context)
        {
            endpoint.ConsumerEntered.Set();
            await endpoint.Gate.Task.ConfigureAwait(false);
        }
    }

    private sealed class RecordingLoggerFactory : ILoggerFactory
    {
        private readonly ConcurrentQueue<(LogLevel Level, string Message)> _entries = new();

        public (LogLevel Level, string Message)[] Snapshot() => [.. _entries];

        public ILogger CreateLogger(string categoryName) => new RecordingLogger(_entries);

        public void AddProvider(ILoggerProvider provider)
        {
        }

        public void Dispose()
        {
        }

        private sealed class RecordingLogger(ConcurrentQueue<(LogLevel Level, string Message)> entries) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state)
                where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(
                LogLevel logLevel,
                EventId eventId,
                TState state,
                Exception? exception,
                Func<TState, Exception?, string> formatter)
                => entries.Enqueue((logLevel, formatter(state, exception)));
        }
    }

    private sealed class Endpoint : IAsyncDisposable
    {
        private readonly Channel<InboundMessage> _channel =
            Channel.CreateBounded<InboundMessage>(new BoundedChannelOptions(4) { SingleWriter = true });
        private readonly CancellationTokenSource _cts =
            CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        private readonly RecordingLoggerFactory _loggerFactory = new();
        private readonly ServiceProvider _provider;
        private readonly ReceiveEndpointRunner _runner;
        private Task? _runTask;

        public Endpoint(string name, DelayedRedeliveryPolicy policy)
        {
            var services = new ServiceCollection();
            services.AddSingleton(this);
            services.AddScoped<GateConsumer>();
            _provider = services.BuildServiceProvider();

            ITransportAdapter adapter = Substitute.For<ITransportAdapter, IDelayedRedeliveryTransport>();
            adapter.TransportName.Returns("thread-state-test");
            adapter.Capabilities.Returns(TransportCapabilities.DelayedRedelivery);
            var transport = (IDelayedRedeliveryTransport)adapter;
            transport.MaxDelay.Returns(TimeSpan.FromDays(1));
#pragma warning disable CA2012 // The substitute's configuration call is not an awaited ValueTask.
            transport.RedeliverAsync(default!, default, default, default).ReturnsForAnyArgs<ValueTask>(
                _ => throw new DelayedRedeliveryRejectedException(name, 1, "nack"));
#pragma warning restore CA2012
            adapter.ConsumeAsync(Arg.Any<string>(), Arg.Any<FlowControlOptions>(), Arg.Any<CancellationToken>())
                .Returns(ci => _channel.Reader.ReadAllAsync(ci.ArgAt<CancellationToken>(2)));
            adapter.SettleAsync(Arg.Any<SettlementAction>(), Arg.Any<InboundMessage>(), Arg.Any<CancellationToken>())
                .Returns(ci =>
                {
                    if (ci.ArgAt<SettlementAction>(0) == SettlementAction.Reject)
                    {
                        Rejected.TrySetResult();
                    }

                    return Task.CompletedTask;
                });

            IDeserializerResolver resolver = Substitute.For<IDeserializerResolver>();
            IMessageDeserializer deserializer = Substitute.For<IMessageDeserializer>();
            deserializer.ContentType.Returns("application/json");
            resolver.Resolve(Arg.Any<string?>()).Returns(deserializer);

            _runner = new ReceiveEndpointRunner(
                new EndpointBinding
                {
                    EndpointName = name,
                    PrefetchCount = 8,
                    ConcurrentMessageLimit = 2,
                    Consumers = [],
                    RawConsumers = [typeof(GateConsumer)],
                    DeadLetterExchange = "dlx",
                },
                adapter,
                resolver,
                Substitute.For<IPublishEndpoint>(),
                Substitute.For<ISendEndpointProvider>(),
                _provider.GetRequiredService<IServiceScopeFactory>(),
                new FlowController(NullLogger<FlowController>.Instance),
                new NullInstrumentation(),
                _loggerFactory.CreateLogger<ReceiveEndpointRunner>(),
                loggerFactory: _loggerFactory,
                delayedRedeliveryPolicy: policy);
        }

        public TaskCompletionSource Gate { get; } = new();

        public ManualResetEventSlim ConsumerEntered { get; } = new();

        public TaskCompletionSource Rejected { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public (LogLevel Level, string Message)[] Logs => _loggerFactory.Snapshot();

        public void Start() => _runTask = _runner.RunAsync(_cts.Token);

        public ValueTask WriteAsync(string messageId) =>
            _channel.Writer.WriteAsync(
                new InboundMessage(
                    messageId: messageId,
                    headers: new Dictionary<string, string>(StringComparer.Ordinal),
                    body: ReadOnlySequence<byte>.Empty,
                    deliveryTag: 1UL),
                _cts.Token);

        public async ValueTask DisposeAsync()
        {
            Gate.TrySetResult();
            _channel.Writer.TryComplete();
            await _cts.CancelAsync();
            if (_runTask is not null)
            {
                try
                {
                    await _runTask.WaitAsync(TimeSpan.FromSeconds(10));
                }
                catch (OperationCanceledException)
                {
                    // Expected: RunAsync observes the runner token on stop.
                }
            }

            _cts.Dispose();
            ConsumerEntered.Dispose();
            await _provider.DisposeAsync();
        }
    }
}
