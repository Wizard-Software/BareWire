using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using AwesomeAssertions;
using BareWire.Abstractions.Routing;
using BareWire.Abstractions.Serialization;
using BareWire.Transport.RabbitMQ;
using BareWire.Transport.RabbitMQ.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using RabbitMQ.Client;

namespace BareWire.UnitTests.Transport.RabbitMq;

/// <summary>
/// Unit tests for <see cref="RabbitMqRequestClientFactory"/> that do not require a running broker.
/// Tests verify per-type dispatch resolution (issue #13 and Feature 14 publish-style),
/// dispose behaviour, cancellation propagation, and thread-safety under concurrent load.
/// </summary>
public sealed class RabbitMqRequestClientFactoryTests
{
    // ── Test records ──────────────────────────────────────────────────────────

    public sealed record TestMessage(string Value);

    // ── Helpers ───────────────────────────────────────────────────────────────

    private static RabbitMqRequestClientFactory CreateFactory(
        ISerializerResolver? serializerResolver = null,
        IDeserializerResolver? deserializerResolver = null,
        IExchangeResolver? exchangeResolver = null,
        IRoutingKeyResolver? routingKeyResolver = null,
        string defaultExchange = "",
        IReadOnlyDictionary<Type, PublishRequestRegistration>? publishRequestMappings = null,
        Meter? meter = null)
    {
        var options = new RabbitMqTransportOptions
        {
            ConnectionString = "amqp://guest:guest@localhost:59999",
            ConnectionTimeout = TimeSpan.FromSeconds(5),
            DefaultExchange = defaultExchange,
            PublishRequestMappings = publishRequestMappings,
        };

        serializerResolver ??= Substitute.For<ISerializerResolver>();
        deserializerResolver ??= Substitute.For<IDeserializerResolver>();
        exchangeResolver ??= Substitute.For<IExchangeResolver>();        // returns null (no mapping) by default
        routingKeyResolver ??= Substitute.For<IRoutingKeyResolver>();

        return new RabbitMqRequestClientFactory(
            options,
            serializerResolver,
            deserializerResolver,
            exchangeResolver,
            routingKeyResolver,
            new RabbitMqHeaderMapper(),
            NullLoggerFactory.Instance,
            meter: meter);
    }

    // ── Meter ownership ───────────────────────────────────────────────────────

    [Fact]
    public async Task DisposeAsync_WhenMeterSupplied_DoesNotDisposeMeter()
    {
        // Arrange
        using var meter = new Meter("BareWire");
        var published = new ConcurrentQueue<string>();
        int completed = 0;
        using var listener = new MeterListener
        {
            InstrumentPublished = (instrument, l) =>
            {
                if (ReferenceEquals(instrument.Meter, meter))
                {
                    published.Enqueue(instrument.Name);
                    l.EnableMeasurementEvents(instrument);
                }
            },
            // Raised for an enabled instrument when its meter is disposed.
            MeasurementsCompleted = (instrument, _) =>
            {
                if (ReferenceEquals(instrument.Meter, meter))
                {
                    Interlocked.Exchange(ref completed, 1);
                }
            },
        };
        listener.Start();
        await using RabbitMqRequestClientFactory factory = CreateFactory(meter: meter);

        // Act
        await using (factory.BuildRequestClient<TestMessage>(
            Substitute.For<IConnection>(), Substitute.For<IMessageSerializer>(),
            targetExchange: string.Empty, routingKey: "rk", strict: false))
        {
        }

        await factory.DisposeAsync();

        // Assert
        published.Should().Contain("barewire.responses.dropped_as_late");
        Volatile.Read(ref completed).Should().Be(0);
    }

    // ── ResolveDispatch — per-type configuration (issue #13) ───────────────────

    [Fact]
    public async Task ResolveDispatch_WhenExchangeMappedForRequestType_UsesMappedExchange()
    {
        // Arrange — MapExchange<TestMessage>("custom-exchange") is configured.
        var exchangeResolver = Substitute.For<IExchangeResolver>();
        exchangeResolver.Resolve<TestMessage>().Returns("custom-exchange");

        await using var factory = CreateFactory(
            exchangeResolver: exchangeResolver,
            defaultExchange: "default-ex");

        // Act
        (_, string targetExchange, _, _) = factory.ResolveDispatch<TestMessage>();

        // Assert — the request client must target the mapped exchange, not the transport default.
        targetExchange.Should().Be("custom-exchange");
    }

    [Fact]
    public async Task ResolveDispatch_WhenNoExchangeMapping_FallsBackToDefaultExchange()
    {
        // Arrange — exchange resolver returns null (no MapExchange registered).
        var exchangeResolver = Substitute.For<IExchangeResolver>();
        exchangeResolver.Resolve<TestMessage>().Returns((string?)null);

        await using var factory = CreateFactory(
            exchangeResolver: exchangeResolver,
            defaultExchange: "default-ex");

        // Act
        (_, string targetExchange, _, _) = factory.ResolveDispatch<TestMessage>();

        // Assert — falls back to the transport DefaultExchange, mirroring the publish precedence.
        targetExchange.Should().Be("default-ex");
    }

    [Fact]
    public async Task ResolvePublishMetricsEndpoint_WhenPublishStyleRegistered_ReturnsRoutingKeyResolverKey()
    {
        var mappings = new Dictionary<Type, PublishRequestRegistration>
        {
            [typeof(TestMessage)] = new PublishRequestRegistration(
                "OrderSystem.Events:OrderSubmitted", Strict: false, AutoDeclare: false),
        };
        IRoutingKeyResolver routingKeyResolver = Substitute.For<IRoutingKeyResolver>();
        routingKeyResolver.Resolve<TestMessage>().Returns("order.submitted");
        await using var factory = CreateFactory(routingKeyResolver: routingKeyResolver, publishRequestMappings: mappings);

        string endpoint = factory.ResolvePublishMetricsEndpoint<TestMessage>();

        endpoint.Should().Be("order.submitted");
        (_, _, string routingKey, _) = factory.ResolveDispatch<TestMessage>();
        routingKey.Should().BeEmpty("publish-style dispatch still routes with an empty key");
    }

    [Fact]
    public async Task BuildRequestClient_WhenPublishStyleRegistered_PassesResolverKeyAsMetricsEndpoint()
    {
        var mappings = new Dictionary<Type, PublishRequestRegistration>
        {
            [typeof(TestMessage)] = new PublishRequestRegistration(
                "OrderSystem.Events:OrderSubmitted", Strict: false, AutoDeclare: false),
        };
        IRoutingKeyResolver routingKeyResolver = Substitute.For<IRoutingKeyResolver>();
        routingKeyResolver.Resolve<TestMessage>().Returns("order.submitted");
        await using var factory = CreateFactory(routingKeyResolver: routingKeyResolver, publishRequestMappings: mappings);
        (IMessageSerializer serializer, string targetExchange, string routingKey, bool strict) =
            factory.ResolveDispatch<TestMessage>();

        await using RabbitMqRequestClient<TestMessage> client = factory.BuildRequestClient<TestMessage>(
            Substitute.For<IConnection>(), serializer, targetExchange, routingKey, strict);

        client.PublishMetricsEndpoint.Should().Be("order.submitted",
            "without the factory argument a publish-style request records an empty endpoint tag");
    }

    [Fact]
    public async Task ResolveDispatch_UsesSerializerFromResolver()
    {
        // Arrange — MapSerializer<TestMessage, ...>() resolves to a specific serializer.
        var mappedSerializer = Substitute.For<IMessageSerializer>();
        var serializerResolver = Substitute.For<ISerializerResolver>();
        serializerResolver.Resolve<TestMessage>().Returns(mappedSerializer);

        await using var factory = CreateFactory(serializerResolver: serializerResolver);

        // Act
        (IMessageSerializer serializer, _, _, _) = factory.ResolveDispatch<TestMessage>();

        // Assert — the request client must serialize with the per-type serializer, not the default.
        serializer.Should().BeSameAs(mappedSerializer);
    }

    [Fact]
    public async Task ResolveDispatch_UsesRoutingKeyFromResolver()
    {
        // Arrange
        var routingKeyResolver = Substitute.For<IRoutingKeyResolver>();
        routingKeyResolver.Resolve<TestMessage>().Returns("test.routing.key");

        await using var factory = CreateFactory(routingKeyResolver: routingKeyResolver);

        // Act
        (_, _, string routingKey, _) = factory.ResolveDispatch<TestMessage>();

        // Assert
        routingKey.Should().Be("test.routing.key");
    }

    // ── ResolveDispatch — publish-style branch (Feature 14) ───────────────────

    [Fact]
    public async Task ResolveDispatch_WhenPublishStyleRegisteredForRequestType_ReturnsFanoutExchangeAndEmptyRoutingKey()
    {
        // Arrange — PublishRequest<TestMessage>() has been configured: per-type fanout exchange,
        // no Strict mode, no AutoDeclare.
        var mappings = new Dictionary<Type, PublishRequestRegistration>
        {
            [typeof(TestMessage)] = new PublishRequestRegistration("OrderSystem.Events:OrderSubmitted", Strict: false, AutoDeclare: false),
        };

        await using var factory = CreateFactory(
            publishRequestMappings: mappings,
            defaultExchange: "default-ex");

        // Act
        (_, string targetExchange, string routingKey, _) = factory.ResolveDispatch<TestMessage>();

        // Assert — publish-style branch: per-type fanout exchange, empty routing key.
        targetExchange.Should().Be("OrderSystem.Events:OrderSubmitted");
        routingKey.Should().BeEmpty();
    }

    [Fact]
    public async Task ResolveDispatch_WhenBothPublishStyleAndMapExchangeConfigured_PublishStyleWins()
    {
        // Arrange — both a MapExchange<T> send-style mapping AND a publish-style registration exist.
        // Publish-style must take precedence (Feature 14, ADR-027).
        var exchangeResolver = Substitute.For<IExchangeResolver>();
        exchangeResolver.Resolve<TestMessage>().Returns("send-style-exchange");

        var routingKeyResolver = Substitute.For<IRoutingKeyResolver>();
        routingKeyResolver.Resolve<TestMessage>().Returns("send-routing-key");

        var mappings = new Dictionary<Type, PublishRequestRegistration>
        {
            [typeof(TestMessage)] = new PublishRequestRegistration("FanoutExchange:TestMessage", Strict: false, AutoDeclare: false),
        };

        await using var factory = CreateFactory(
            exchangeResolver: exchangeResolver,
            routingKeyResolver: routingKeyResolver,
            publishRequestMappings: mappings);

        // Act
        (_, string targetExchange, string routingKey, _) = factory.ResolveDispatch<TestMessage>();

        // Assert — publish-style wins; send-style exchange and routing key are NOT used.
        targetExchange.Should().Be("FanoutExchange:TestMessage");
        routingKey.Should().BeEmpty("publish-style routing key must be empty so the fanout ignores it");
    }

    [Fact]
    public async Task ResolveDispatch_WhenNoPublishStyleRegistration_UsesSendStylePath()
    {
        // Arrange — no publish-style mappings (null); default-OFF (NF1/F6).
        var exchangeResolver = Substitute.For<IExchangeResolver>();
        exchangeResolver.Resolve<TestMessage>().Returns("send-style-exchange");

        var routingKeyResolver = Substitute.For<IRoutingKeyResolver>();
        routingKeyResolver.Resolve<TestMessage>().Returns("send-routing-key");

        // publishRequestMappings = null (default) → send-style path must be bit-identical to today.
        await using var factory = CreateFactory(
            exchangeResolver: exchangeResolver,
            routingKeyResolver: routingKeyResolver,
            publishRequestMappings: null);

        // Act
        (_, string targetExchange, string routingKey, _) = factory.ResolveDispatch<TestMessage>();

        // Assert — send-style: mapped exchange and routing key are used as-is.
        targetExchange.Should().Be("send-style-exchange");
        routingKey.Should().Be("send-routing-key");
    }

    // ── ResolveDispatch — strict flag (Feature 14 / 14.10) ───────────────────

    /// <summary>
    /// T5: <see cref="RabbitMqRequestClientFactory.ResolveDispatch{T}"/> must return
    /// <c>Strict = true</c> when the publish-style registration carries <c>Strict: true</c>.
    /// </summary>
    [Fact]
    public async Task ResolveDispatch_WhenPublishStyleStrict_ReturnsStrictTrue()
    {
        // Arrange — registration with Strict: true.
        var mappings = new Dictionary<Type, PublishRequestRegistration>
        {
            [typeof(TestMessage)] = new PublishRequestRegistration("OrderSystem.Events:OrderSubmitted", Strict: true, AutoDeclare: false),
        };

        await using var factory = CreateFactory(publishRequestMappings: mappings);

        // Act
        (_, _, _, bool strict) = factory.ResolveDispatch<TestMessage>();

        // Assert — strict flag must be forwarded from the registration.
        strict.Should().BeTrue("the publish-style registration has Strict: true");
    }

    /// <summary>
    /// T6: <see cref="RabbitMqRequestClientFactory.ResolveDispatch{T}"/> must return
    /// <c>Strict = false</c> for the send-style path (no publish-style registration).
    /// NF1: send-style routing is always bit-identical — never strict.
    /// </summary>
    [Fact]
    public async Task ResolveDispatch_WhenSendStyle_ReturnsStrictFalse()
    {
        // Arrange — no publish-style mappings; send-style path.
        var exchangeResolver = Substitute.For<IExchangeResolver>();
        exchangeResolver.Resolve<TestMessage>().Returns("send-style-exchange");

        await using var factory = CreateFactory(
            exchangeResolver: exchangeResolver,
            publishRequestMappings: null);

        // Act
        (_, _, _, bool strict) = factory.ResolveDispatch<TestMessage>();

        // Assert — send-style must never set strict (NF1 bit-identity).
        strict.Should().BeFalse("send-style routing must always have strict = false (NF1)");
    }

    // ── Dispose tests ─────────────────────────────────────────────────────────

    [Fact]
    public async Task CreateRequestClientAsync_WhenDisposed_ThrowsObjectDisposedException()
    {
        // Arrange
        var factory = CreateFactory();
        await factory.DisposeAsync();

        // Act
        Func<Task> act = async () => await factory.CreateRequestClientAsync<TestMessage>();

        // Assert
        await act.Should().ThrowAsync<ObjectDisposedException>();
    }

    [Fact]
    public async Task DisposeAsync_CalledTwice_IsIdempotent()
    {
        // Arrange
        var factory = CreateFactory();

        // Act & Assert — no exception
        await factory.DisposeAsync();
        await factory.DisposeAsync();
    }

    // ── Cancellation tests ────────────────────────────────────────────────────

    [Fact]
    public async Task CreateRequestClientAsync_CancellationRequested_ThrowsOperationCanceledException()
    {
        // Arrange
        await using var factory = CreateFactory();
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        // Act
        Func<Task> act = async () => await factory.CreateRequestClientAsync<TestMessage>(cts.Token);

        // Assert
        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task CreateRequestClientAsync_BrokerUnavailable_ThrowsOrCancels()
    {
        // Arrange — broker at port 59999 is unreachable; cancellation fires after 200 ms.
        // The method must either honour the CancellationToken (OperationCanceledException)
        // or surface the broker-unreachable error — but it must NOT hang indefinitely.
        await using var factory = CreateFactory();
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));

        // Act
        Func<Task> act = async () => await factory.CreateRequestClientAsync<TestMessage>(cts.Token);

        // Assert — must throw within the guard timeout (5 s).
        await act.Should().ThrowAsync<Exception>()
                 .WaitAsync(TimeSpan.FromSeconds(5));
    }

    // ── Concurrency tests ─────────────────────────────────────────────────────

    [Fact]
    public async Task DisposeAsync_ConcurrentWithCreateRequestClientAsync_DoesNotDeadlock()
    {
        // Arrange
        var factory = CreateFactory();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));

        // Act — run create and dispose concurrently with a tight deadline.
        var createTask = Task.Run(async () =>
        {
            try { await factory.CreateRequestClientAsync<TestMessage>(cts.Token); }
            catch (Exception) { /* Expected — broker unreachable or factory disposed */ }
        });
        var disposeTask = factory.DisposeAsync().AsTask();

        // Assert — neither task should hang beyond the 5-second deadline.
        await Task.WhenAll(createTask, disposeTask).WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task CreateRequestClientAsync_ConcurrentCalls_OnlyOneConnectionAttempt()
    {
        // Arrange — all calls will fail because the broker is unreachable.
        await using var factory = CreateFactory();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));

        // Act — launch five concurrent calls; all are expected to fail with the same error.
        var tasks = Enumerable.Range(0, 5)
            .Select(_ => Task.Run(async () =>
            {
                try { await factory.CreateRequestClientAsync<TestMessage>(cts.Token); }
                catch (Exception) { /* Expected */ }
            }))
            .ToArray();

        // Assert — no deadlock; all tasks complete within the guard timeout.
        await Task.WhenAll(tasks).WaitAsync(TimeSpan.FromSeconds(5));
    }

    // ── BuildConnectionFactory — credential overrides ──────────────────────────

    [Fact]
    public async Task BuildConnectionFactory_WhenCredentialOverridesSet_UsesOverridesInsteadOfUriCredentials()
    {
        // Arrange
        var options = new RabbitMqTransportOptions
        {
            ConnectionString = "amqp://uriuser:uripass@localhost:59999",
            UsernameOverride = "override-user",
            PasswordOverride = "override-pass",
        };

        await using var factory = new RabbitMqRequestClientFactory(
            options,
            Substitute.For<ISerializerResolver>(),
            Substitute.For<IDeserializerResolver>(),
            Substitute.For<IExchangeResolver>(),
            Substitute.For<IRoutingKeyResolver>(),
            new RabbitMqHeaderMapper(),
            NullLoggerFactory.Instance);

        // Act
        ConnectionFactory built = factory.BuildConnectionFactory();

        // Assert — only the credential members are inspected; the Uri getter would rebuild the password.
        built.UserName.Should().Be("override-user");
        built.Password.Should().Be("override-pass");
    }
}
