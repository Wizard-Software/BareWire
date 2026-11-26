#pragma warning disable CA2012 // NSubstitute .Returns()/Received on ValueTask is a known false positive
using System.Buffers;
using System.Collections.Concurrent;
using System.Net.Security;
using System.Reflection;
using AwesomeAssertions;
using BareWire.Abstractions;
using BareWire.Abstractions.Topology;
using BareWire.Abstractions.Transport;
using BareWire.Transport.RabbitMQ;
using Microsoft.Extensions.Logging;
using NSubstitute;
using NSubstitute.Core;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;
using BwExchangeType = BareWire.Abstractions.ExchangeType;

namespace BareWire.UnitTests.Transport.RabbitMq;

/// <summary>
/// Guards the split of the adapter's broker connections: one connection for consumption, topology and settlement,
/// and one for every publication, both built by the same factory logic and named by role.
/// </summary>
public sealed class RabbitMqTransportAdapterConnectionSplitTests
{
    // Literals on purpose: the tests pin the names the broker management UI shows.
    private const string ConsumeName = "BareWire-consume";
    private const string PublishName = "BareWire-publish";

    // Upper bound for an assertion that must not hang; never a fixed delay.
    private static readonly TimeSpan Guard = TimeSpan.FromSeconds(5);

    private sealed class Harness : IAsyncDisposable
    {
        internal required RabbitMqTransportAdapter Adapter { get; init; }

        internal required IConnection Consume { get; init; }

        internal required IConnection Publish { get; init; }

        internal required IChannel ConsumeChannel { get; init; }

        internal required IChannel PublishChannel { get; init; }

        internal required CapturingLogger<RabbitMqTransportAdapter> Logger { get; init; }

        internal ConcurrentQueue<ConnectionFactory> Factories { get; } = new();

        internal IAsyncBasicConsumer? Consumer { get; set; }

        internal string[] Names => [.. Factories.Select(f => f.ClientProvidedName ?? "<unset>")];

        public ValueTask DisposeAsync() => Adapter.DisposeAsync();
    }

    private static Harness CreateHarness(RabbitMqTransportOptions? options = null)
    {
        options ??= new RabbitMqTransportOptions();
        if (string.IsNullOrEmpty(options.ConnectionString))
        {
            options.ConnectionString = "amqp://guest:guest@rabbit.example:5672/";
        }

        var logger = new CapturingLogger<RabbitMqTransportAdapter>();
        var adapter = new RabbitMqTransportAdapter(options, logger);

        IChannel consumeChannel = CreateOpenChannel();
        IChannel publishChannel = CreateOpenChannel();
        IConnection consume = CreateOpenConnection(consumeChannel);
        IConnection publish = CreateOpenConnection(publishChannel);

        var harness = new Harness
        {
            Adapter = adapter,
            Consume = consume,
            Publish = publish,
            ConsumeChannel = consumeChannel,
            PublishChannel = publishChannel,
            Logger = logger,
        };

        // A fake broker: the connection returned depends on the role the adapter put into the factory.
        adapter.CreateConnection = (factory, _) =>
        {
            harness.Factories.Enqueue(factory);
            return Task.FromResult(factory.ClientProvidedName == PublishName ? publish : consume);
        };

        consumeChannel.BasicConsumeAsync(
                Arg.Any<string>(), Arg.Any<bool>(), Arg.Any<string>(), Arg.Any<bool>(), Arg.Any<bool>(),
                Arg.Any<IDictionary<string, object?>?>(), Arg.Any<IAsyncBasicConsumer>(), Arg.Any<CancellationToken>())
            .Returns(callInfo =>
            {
                harness.Consumer = callInfo.ArgAt<IAsyncBasicConsumer>(6);
                return Task.FromResult("ctag-1");
            });

        return harness;
    }

    private static IConnection CreateOpenConnection(IChannel channel)
    {
        IConnection connection = Substitute.For<IConnection>();
        connection.IsOpen.Returns(true);
        connection.Endpoint.Returns(new AmqpTcpEndpoint("localhost", 5672));
        connection.CloseAsync(
                Arg.Any<ushort>(), Arg.Any<string>(), Arg.Any<TimeSpan>(), Arg.Any<bool>(),
                Arg.Any<CancellationToken>())
            .Returns(Task.CompletedTask);
        connection.DisposeAsync().Returns(_ => ValueTask.CompletedTask);
        connection.CreateChannelAsync(Arg.Any<CreateChannelOptions?>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(channel));
        return connection;
    }

    private static IChannel CreateOpenChannel()
    {
        IChannel channel = Substitute.For<IChannel>();
        channel.IsOpen.Returns(true);
        channel.CloseAsync(Arg.Any<ushort>(), Arg.Any<string>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(Task.CompletedTask);
        channel.CloseAsync(Arg.Any<CancellationToken>()).Returns(Task.CompletedTask);
        channel.DisposeAsync().Returns(_ => ValueTask.CompletedTask);
        channel.BasicPublishAsync(
                Arg.Any<string>(), Arg.Any<string>(), Arg.Any<bool>(), Arg.Any<BasicProperties>(),
                Arg.Any<ReadOnlyMemory<byte>>(), Arg.Any<CancellationToken>())
            .Returns(_ => ValueTask.CompletedTask);
        channel.BasicAckAsync(Arg.Any<ulong>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(_ => ValueTask.CompletedTask);
        channel.BasicQosAsync(Arg.Any<uint>(), Arg.Any<ushort>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(Task.CompletedTask);
        channel.BasicCancelAsync(Arg.Any<string>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(Task.CompletedTask);
        channel.BasicNackAsync(Arg.Any<ulong>(), Arg.Any<bool>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(_ => ValueTask.CompletedTask);
        return channel;
    }

    // EnsureConnectedAsync is private; the call is made through reflection, like the neighbouring adapter tests.
    private static Task InvokeEnsureConnectedAsync(RabbitMqTransportAdapter adapter) =>
        (Task)typeof(RabbitMqTransportAdapter)
            .GetMethod("EnsureConnectedAsync", BindingFlags.NonPublic | BindingFlags.Instance)!
            .Invoke(adapter, [CancellationToken.None])!;

    private static ConcurrentDictionary<string, IChannel> GetConsumerChannels(RabbitMqTransportAdapter adapter) =>
        (ConcurrentDictionary<string, IChannel>)typeof(RabbitMqTransportAdapter)
            .GetField("_activeConsumerChannels", BindingFlags.NonPublic | BindingFlags.Instance)!
            .GetValue(adapter)!;

    private static OutboundMessage CreateOutboundMessage() =>
        new(
            "rk",
            new Dictionary<string, string> { ["BW-Exchange"] = "ex" },
            new byte[] { 1, 2, 3 },
            "application/json");

    private static InboundMessage CreateInboundMessage(string channelId, ulong deliveryTag) =>
        new(
            "m-1",
            new Dictionary<string, string> { ["BW-ConsumerChannelId"] = channelId },
            ReadOnlySequence<byte>.Empty,
            deliveryTag);

    private static bool IsConfirmChannelRequest(ICall call) =>
        call.GetMethodInfo().Name == "CreateChannelAsync" &&
        call.GetArguments()[0] is CreateChannelOptions { PublisherConfirmationsEnabled: true };

    [Fact]
    public async Task SendBatchAsync_AfterConsumeConnectionOpened_PublishesOnPublishConnectionOnly()
    {
        // Arrange
        await using Harness h = CreateHarness();
        await InvokeEnsureConnectedAsync(h.Adapter).WaitAsync(Guard);

        // Act
        await h.Adapter.SendBatchAsync([CreateOutboundMessage()]).WaitAsync(Guard);

        // Assert
        await h.Consume.DidNotReceive().CreateChannelAsync(
            Arg.Any<CreateChannelOptions?>(), Arg.Any<CancellationToken>());
        await h.Publish.Received(1).CreateChannelAsync(
            Arg.Is<CreateChannelOptions?>(o => o!.PublisherConfirmationsEnabled), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ParkHeadDurablyAsync_WhenConsumeConnectionOpen_CreatesConfirmChannelOnPublishConnection()
    {
        // Arrange
        await using Harness h = CreateHarness();
        await InvokeEnsureConnectedAsync(h.Adapter).WaitAsync(Guard);
        IChannel consumer = CreateOpenChannel();
        GetConsumerChannels(h.Adapter)["ch-1"] = consumer;
        using InboundMessage message = CreateInboundMessage("ch-1", deliveryTag: 42);

        // Act
        DurableSettlementResult result =
            await h.Adapter.ParkHeadDurablyAsync(message, "dlx", "dlq").WaitAsync(Guard);

        // Assert
        result.IsDurablyConfirmed.Should().BeTrue();
        await h.Consume.DidNotReceive().CreateChannelAsync(
            Arg.Any<CreateChannelOptions?>(), Arg.Any<CancellationToken>());
        await h.Publish.Received(1).CreateChannelAsync(
            Arg.Is<CreateChannelOptions?>(o => o!.PublisherConfirmationsEnabled), Arg.Any<CancellationToken>());
        await consumer.Received(1).BasicAckAsync(42UL, false, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ConsumeConnection_AfterSendAndPark_NeverCarriesPublisherConfirmChannel()
    {
        // Arrange
        await using Harness h = CreateHarness();
        await InvokeEnsureConnectedAsync(h.Adapter).WaitAsync(Guard);
        IChannel consumer = CreateOpenChannel();
        GetConsumerChannels(h.Adapter)["ch-1"] = consumer;
        using InboundMessage message = CreateInboundMessage("ch-1", deliveryTag: 42);

        // Act
        await h.Adapter.SendBatchAsync([CreateOutboundMessage()]).WaitAsync(Guard);
        await h.Adapter.ParkHeadDurablyAsync(message, "dlx", "dlq").WaitAsync(Guard);

        // Assert
        h.Consume.ReceivedCalls().Where(IsConfirmChannelRequest).Should().BeEmpty();
        h.Publish.ReceivedCalls().Where(IsConfirmChannelRequest).Should().HaveCount(2);
    }

    [Fact]
    public async Task DeployTopologyAsync_AfterPublishConnectionOpened_CreatesTopologyChannelOnConsumeConnection()
    {
        // Arrange
        await using Harness h = CreateHarness();
        await h.Adapter.SendBatchAsync([CreateOutboundMessage()]).WaitAsync(Guard);
        var topology = new TopologyDeclaration
        {
            Exchanges = [new ExchangeDeclaration("orders", BwExchangeType.Topic)],
        };

        // Act
        await h.Adapter.DeployTopologyAsync(topology).WaitAsync(Guard);

        // Assert — one channel on each connection: the batch channel on publish, the topology channel on consume.
        await h.Consume.Received(1).CreateChannelAsync(
            Arg.Any<CreateChannelOptions?>(), Arg.Any<CancellationToken>());
        await h.Publish.Received(1).CreateChannelAsync(
            Arg.Any<CreateChannelOptions?>(), Arg.Any<CancellationToken>());
        h.ConsumeChannel.ReceivedCalls().Count(c => c.GetMethodInfo().Name == "ExchangeDeclareAsync")
            .Should().Be(1);
    }

    [Fact]
    public async Task ConsumeAsync_AfterPublishConnectionOpened_CreatesConsumerChannelOnConsumeConnection()
    {
        // Arrange
        await using Harness h = CreateHarness();
        await h.Adapter.SendBatchAsync([CreateOutboundMessage()]).WaitAsync(Guard);
        using var cts = new CancellationTokenSource(Guard);
        IAsyncEnumerator<InboundMessage> enumerator = h.Adapter
            .ConsumeAsync("orders-queue", new FlowControlOptions(), cts.Token)
            .GetAsyncEnumerator(cts.Token);
        ValueTask<bool> pendingMove = enumerator.MoveNextAsync();

        try
        {
            while (h.Consumer is null && !pendingMove.IsCompleted)
            {
                cts.Token.ThrowIfCancellationRequested();
                await Task.Delay(1, cts.Token);
            }

            h.Consumer.Should().NotBeNull("basic.consume must have been issued");

            // Assert — the consumer channel is on the consume connection; publish only carried the batch channel.
            await h.Consume.Received(1).CreateChannelAsync(
                Arg.Is<CreateChannelOptions?>(o => !o!.PublisherConfirmationsEnabled),
                Arg.Any<CancellationToken>());
            await h.Publish.Received(1).CreateChannelAsync(
                Arg.Any<CreateChannelOptions?>(), Arg.Any<CancellationToken>());
        }
        finally
        {
            await cts.CancelAsync();
            try
            {
                await pendingMove;
            }
            catch (OperationCanceledException)
            {
                // Expected: the token is honoured before every read.
            }

            await enumerator.DisposeAsync();
        }
    }

    [Fact]
    public async Task SendBatchAsync_WhenNeverConsumed_OpensOnlyPublishConnection()
    {
        // Arrange
        await using Harness h = CreateHarness();

        // Act
        await h.Adapter.SendBatchAsync([CreateOutboundMessage()]).WaitAsync(Guard);

        // Assert
        h.Names.Should().Equal(PublishName);
    }

    [Fact]
    public async Task Connections_Always_UseRoleSuffixedClientProvidedNames()
    {
        // Arrange
        await using Harness h = CreateHarness();

        // Act
        await InvokeEnsureConnectedAsync(h.Adapter).WaitAsync(Guard);
        await h.Adapter.SendBatchAsync([CreateOutboundMessage()]).WaitAsync(Guard);

        // Assert
        h.Names.Should().Equal(ConsumeName, PublishName);
    }

    [Theory]
    [InlineData("configureTls")]
    [InlineData("sslOptions")]
    [InlineData("amqpsWithoutTls")]
    public async Task Connections_WithTlsVariant_BuildIdenticalTlsAndCredentialsOnBothFactories(string variant)
    {
        // Arrange — the override credentials differ from the URI user info on purpose.
        var options = new RabbitMqTransportOptions
        {
            ConnectionString = "amqps://uri-user:uri-pass@rabbit.example:5671/vh",
            UsernameOverride = "override-user",
            PasswordOverride = "override-pass",
        };

        if (variant == "configureTls")
        {
            options.ConfigureTls = t => t
                .WithCertificate("c.pfx", "pw")
                .WithServerValidation(SslPolicyErrors.RemoteCertificateNameMismatch);
        }
        else if (variant == "sslOptions")
        {
            options.SslOptions = new SslOption("rabbit.example", "c.pfx", enabled: true);
        }

        await using Harness h = CreateHarness(options);

        // Act
        await InvokeEnsureConnectedAsync(h.Adapter).WaitAsync(Guard);
        await h.Adapter.SendBatchAsync([CreateOutboundMessage()]).WaitAsync(Guard);

        // Assert
        ConnectionFactory consume = h.Factories.Single(f => f.ClientProvidedName == ConsumeName);
        ConnectionFactory publish = h.Factories.Single(f => f.ClientProvidedName == PublishName);

        publish.Ssl.Enabled.Should().Be(consume.Ssl.Enabled);
        publish.Ssl.ServerName.Should().Be(consume.Ssl.ServerName);
        publish.Ssl.Version.Should().Be(consume.Ssl.Version);
        publish.Ssl.CertPath.Should().Be(consume.Ssl.CertPath);
        publish.Ssl.CertPassphrase.Should().Be(consume.Ssl.CertPassphrase);
        publish.Ssl.AcceptablePolicyErrors.Should().Be(consume.Ssl.AcceptablePolicyErrors);
        publish.Ssl.CheckCertificateRevocation.Should().Be(consume.Ssl.CheckCertificateRevocation);
        publish.VirtualHost.Should().Be(consume.VirtualHost);
        publish.Endpoint.Should().Be(consume.Endpoint);
        publish.AutomaticRecoveryEnabled.Should().Be(consume.AutomaticRecoveryEnabled);
        publish.NetworkRecoveryInterval.Should().Be(consume.NetworkRecoveryInterval);
        publish.UserName.Should().Be("override-user");
        consume.UserName.Should().Be("override-user");
        publish.Password.Should().Be("override-pass");
        consume.Password.Should().Be("override-pass");

        if (variant == "amqpsWithoutTls")
        {
            // The Uri setter enables TLS for the amqps scheme, so the factories are TLS-enabled even without
            // any TLS configuration.
            consume.Ssl.Enabled.Should().BeTrue();
            publish.Ssl.Enabled.Should().BeTrue();
        }
        else
        {
            publish.Ssl.Enabled.Should().BeTrue();
            publish.Ssl.CertPath.Should().Be("c.pfx");
        }
    }

    [Fact]
    public async Task DisposeAsync_WithBothConnectionsOpen_ClosesEachConnectionOnce()
    {
        // Arrange
        await using Harness h = CreateHarness();
        await InvokeEnsureConnectedAsync(h.Adapter).WaitAsync(Guard);
        await h.Adapter.SendBatchAsync([CreateOutboundMessage()]).WaitAsync(Guard);

        // Act
        await h.Adapter.DisposeAsync();

        // Assert
        await h.Consume.Received(1).CloseAsync(
            Arg.Any<ushort>(), Arg.Any<string>(), Arg.Any<TimeSpan>(), Arg.Any<bool>(), Arg.Any<CancellationToken>());
        await h.Publish.Received(1).CloseAsync(
            Arg.Any<ushort>(), Arg.Any<string>(), Arg.Any<TimeSpan>(), Arg.Any<bool>(), Arg.Any<CancellationToken>());
        await h.Consume.Received(1).DisposeAsync();
        await h.Publish.Received(1).DisposeAsync();
    }

    [Fact]
    public async Task ConnectionShutdown_OnPublishConnection_LogsPublishConnectionName()
    {
        // Arrange
        await using Harness h = CreateHarness();
        await h.Adapter.SendBatchAsync([CreateOutboundMessage()]).WaitAsync(Guard);

        // Act
        h.Publish.ConnectionShutdownAsync += Raise.Event<AsyncEventHandler<ShutdownEventArgs>>(
            h.Publish, new ShutdownEventArgs(ShutdownInitiator.Peer, 320, "CONNECTION_FORCED"));
        h.Publish.RecoverySucceededAsync += Raise.Event<AsyncEventHandler<AsyncEventArgs>>(
            h.Publish, new AsyncEventArgs());

        // Assert
        h.Logger.Events.Where(e => e.Level == LogLevel.Warning).Should().ContainSingle()
            .Which.Message.Should().Contain(PublishName);
        h.Logger.Events.Where(e => e.Level == LogLevel.Information && e.Message.Contains("recovery"))
            .Should().ContainSingle().Which.Message.Should().Contain(PublishName);
    }

    /// <summary>Minimal logger that captures emitted log events for assertion.</summary>
    private sealed class CapturingLogger<T> : ILogger<T>
    {
        private readonly object _gate = new();
        private readonly List<(LogLevel Level, string Message)> _events = [];

        public IReadOnlyList<(LogLevel Level, string Message)> Events
        {
            get
            {
                lock (_gate)
                {
                    return _events.ToArray();
                }
            }
        }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            lock (_gate)
            {
                _events.Add((logLevel, formatter(state, exception)));
            }
        }
    }
}
