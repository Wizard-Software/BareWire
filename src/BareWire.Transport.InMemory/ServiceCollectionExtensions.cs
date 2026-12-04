using System.Diagnostics.Metrics;
using BareWire.Abstractions;
using BareWire.Abstractions.Configuration;
using BareWire.Abstractions.Exceptions;
using BareWire.Abstractions.Observability;
using BareWire.Abstractions.Routing;
using BareWire.Abstractions.Serialization;
using BareWire.Abstractions.Topology;
using BareWire.Abstractions.Transport;
using BareWire.Transport.InMemory.Configuration;
using BareWire.Transport.InMemory.Internal;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace BareWire.Transport.InMemory;

/// <summary>
/// Provides extension methods on <see cref="IServiceCollection"/> for registering the BareWire
/// in-memory transport with the .NET dependency injection container.
/// </summary>
public static class ServiceCollectionExtensions
{
    /// <summary>
    /// Registers the in-memory transport adapter as <see cref="ITransportAdapter"/> with the
    /// dependency injection container, along with a container-scoped <see cref="InMemoryBroker"/>
    /// singleton. Call this before <c>AddBareWire()</c> or alongside it.
    /// </summary>
    /// <remarks>
    /// <para>
    /// See the <see cref="IInMemoryConfigurator"/> remarks for the transport's delivery guarantee
    /// (explicitly at-most-once) and trust boundary (all publishers and consumers wired through this
    /// container share the trust boundary of the hosting process).
    /// </para>
    /// <para>
    /// Options are validated when this method builds them — a misconfiguration throws
    /// <see cref="BareWire.Abstractions.Exceptions.BareWireConfigurationException"/> here, during
    /// application startup, rather than at the first publish or consume call.
    /// </para>
    /// <para>
    /// Call this method once per <see cref="IServiceCollection"/>. A second call on the same collection
    /// throws <see cref="BareWire.Abstractions.Exceptions.BareWireConfigurationException"/>
    /// before its configuration delegate runs and leaves the first registration untouched, so declare every
    /// queue, binding and routing mapping in a single call.
    /// </para>
    /// <para>
    /// Also registers a hosted service that logs, once at startup, the transport's at-most-once delivery
    /// guarantee (Warning in the Production environment, Information otherwise) and a warning when the
    /// transactional outbox is enabled without an inbox for consumers of fanout or topic queues. The
    /// hosted service only runs under a generic host (an <c>IHost</c> or ASP.NET Core application) that
    /// starts registered <see cref="Microsoft.Extensions.Hosting.IHostedService"/> instances — starting
    /// the bus directly via <c>IBusControl</c> without a generic host does not trigger it. A standard
    /// EF Core outbox registration (<c>AddBareWireOutbox</c>) always registers an inbox alongside the
    /// outbox, so the fanout warning is reserved for a custom outbox registration that omits the inbox.
    /// </para>
    /// <para>
    /// The adapter's logger and metrics are both resolved from the container, and both are optional: an
    /// unregistered <see cref="ILogger{TCategoryName}"/> of <see cref="InMemoryTransportAdapter"/> falls
    /// back to a no-op logger, and an unregistered <see cref="IMeterFactory"/> leaves every instrument
    /// uncreated — today's behavior. When an <see cref="IMeterFactory"/> is registered, the meter it
    /// creates (named <c>"BareWire"</c>, the same meter <c>BareWire.Observability</c> registers its own
    /// instruments on) is owned and disposed by that factory, never by this adapter. The adapter's
    /// <see cref="TimeProvider"/> is deliberately <em>not</em> resolved from the container: it drives
    /// defer-timer and drain-polling delays, and a test <c>FakeTimeProvider</c> registered in a host
    /// container would freeze both — the adapter keeps its own default (<see cref="TimeProvider.System"/>).
    /// </para>
    /// </remarks>
    /// <param name="services">The <see cref="IServiceCollection"/> to register services into.</param>
    /// <param name="configure">
    /// A delegate that configures the in-memory transport via <see cref="IInMemoryConfigurator"/>.
    /// </param>
    /// <returns>The same <see cref="IServiceCollection"/> to allow chaining.</returns>
    /// <exception cref="ArgumentNullException">
    /// Thrown when <paramref name="services"/> or <paramref name="configure"/> is <see langword="null"/>.
    /// </exception>
    /// <exception cref="BareWire.Abstractions.Exceptions.BareWireConfigurationException">
    /// Thrown when the configured options fail validation (see <see cref="IInMemoryConfigurator"/> for
    /// the per-option rules), when this method was already called on <paramref name="services"/>, or when
    /// another transport is already registered in <paramref name="services"/>.
    /// </exception>
    public static IServiceCollection AddBareWireInMemory(
        this IServiceCollection services,
        Action<IInMemoryConfigurator> configure)
        => ServiceCollectionExtensions.AddBareWireInMemory(services, configure, delayedRedeliveryTimeProvider: null);

    /// <summary>
    /// Registers the in-memory transport exactly like the public overload, additionally letting a test host
    /// drive the delayed-redelivery timers with its own <see cref="TimeProvider"/>. The clock reaches only the
    /// delayed-redelivery scheduler; drain polling, settlement budgets and the other timers keep the default clock.
    /// </summary>
    /// <remarks>
    /// Deliberately a plain static method (not an extension) so it never competes with the public overload
    /// during overload resolution; callers invoke it fully qualified.
    /// </remarks>
    /// <param name="services">The <see cref="IServiceCollection"/> to register services into.</param>
    /// <param name="configure">A delegate that configures the in-memory transport.</param>
    /// <param name="delayedRedeliveryTimeProvider">
    /// The clock for delayed-redelivery timers, or <see langword="null"/> to use the adapter's default.
    /// </param>
    /// <returns>The same <see cref="IServiceCollection"/> to allow chaining.</returns>
    internal static IServiceCollection AddBareWireInMemory(
        IServiceCollection services,
        Action<IInMemoryConfigurator> configure,
        TimeProvider? delayedRedeliveryTimeProvider)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configure);

        // Fail fast on a repeated call for this transport: every registration below uses TryAdd, so a second
        // call's receive endpoints, topology and options would be silently ignored. Runs before configure(...)
        // and before any TryAdd/Replace, so a rejected call leaves the first registration untouched.
        if (services.Any(d => d.ServiceType == typeof(InMemoryTransportOptions) && !d.IsKeyedService))
        {
            throw new BareWireConfigurationException(
                optionName: "AddBareWireInMemory",
                optionValue: "already called for this service collection",
                expectedValue: "a single AddBareWireInMemory(...) call per service collection. A second call's " +
                               "receive endpoints, topology and mappings would be ignored. Declare every receive " +
                               "endpoint, topology and mapping in one AddBareWireInMemory(...) delegate");
        }

        // Fail fast when another transport's adapter is already registered: the core bus resolves exactly one
        // non-keyed ITransportAdapter and one endpoint list, so this transport would be silently ignored.
        // Runs before configure(...) and any TryAdd/Replace so a rejected call leaves no partial registration.
        if (services.Any(d => d.ServiceType == typeof(ITransportAdapter) && !d.IsKeyedService)
            && !services.Any(d => d.ServiceType == typeof(InMemoryTransportOptions)))
        {
            throw new BareWireConfigurationException(
                optionName: "AddBareWireInMemory",
                optionValue: "another transport is already registered",
                expectedValue: "a single transport per service collection. Multiple transports in one service " +
                               "collection are not supported yet: the bus resolves exactly one ITransportAdapter and " +
                               "one list of receive endpoints, so a second transport's adapter and endpoints would be " +
                               "ignored. Register only one AddBareWire<Transport>(...) call per service collection");
        }

        var configurator = new InMemoryConfigurator();
        configure(configurator);
        InMemoryTransportOptions options = configurator.Build();
        options.DelayedRedeliveryTimeProvider = delayedRedeliveryTimeProvider;

        services.TryAddSingleton(options);

        // Register routing key / exchange resolvers with the explicit mappings from MapRoutingKey<T> /
        // MapExchange<T>. Uses Replace to always override the default resolver from AddBareWire(),
        // mirroring the broker-backed transports — otherwise per-type mappings are captured but never
        // reach the PublishAsync<T> path.
        var routingKeyResolver = new RoutingKeyResolver(options.RoutingKeyMappings);
        services.Replace(ServiceDescriptor.Singleton<IRoutingKeyResolver>(routingKeyResolver));

        var exchangeResolver = new ExchangeResolver(options.ExchangeMappings);
        services.Replace(ServiceDescriptor.Singleton<IExchangeResolver>(exchangeResolver));

        services.TryAddSingleton(sp => new InMemoryBroker(sp.GetRequiredService<InMemoryTransportOptions>()));

        // One reply registry per container, shared by the adapter's send path (which intercepts replies) and the
        // request client factory (whose clients register their reply addresses). The factory resolves the adapter
        // through the container — possibly a decorator — so the registry cannot be reached through the adapter.
        services.TryAddSingleton(sp => new InMemoryReplyRegistry(
            sp.GetService<ILogger<InMemoryReplyRegistry>>() ?? NullLogger<InMemoryReplyRegistry>.Instance));

        services.TryAddSingleton<ITransportAdapter>(sp => new InMemoryTransportAdapter(
            sp.GetRequiredService<InMemoryTransportOptions>(),
            sp.GetRequiredService<InMemoryBroker>(),
            logger: sp.GetService<ILogger<InMemoryTransportAdapter>>(),
            meter: sp.GetService<IMeterFactory>()?.Create(InMemoryTransportMetrics.MeterName),
            replies: sp.GetRequiredService<InMemoryReplyRegistry>()));
            // TimeProvider is intentionally NOT resolved here — see the remarks above: it drives the
            // adapter's defer timers and drain polling/timeouts, and a FakeTimeProvider registered for
            // tests elsewhere in the same container would freeze both. The adapter keeps its own
            // default (TimeProvider.System).

        // Request/response. Replace (not TryAdd): a factory left over from another transport must never survive
        // here, or requests would be sent to a different broker than the one this container's bus uses.
        // The deserializer resolver is optional — a container that registers only a default deserializer
        // (for example the test harness) still builds its bus, because the bus resolves this factory eagerly.
        services.Replace(ServiceDescriptor.Singleton<IRequestClientFactory>(sp => new InMemoryRequestClientFactory(
            () => sp.GetRequiredService<ITransportAdapter>(),
            sp.GetRequiredService<InMemoryReplyRegistry>(),
            sp.GetRequiredService<InMemoryTransportOptions>(),
            sp.GetRequiredService<ISerializerResolver>(),
            sp.GetService<IDeserializerResolver>()
                ?? new SingleDeserializerResolver(sp.GetRequiredService<IMessageDeserializer>()),
            sp.GetRequiredService<IExchangeResolver>(),
            sp.GetRequiredService<IRoutingKeyResolver>(),
            sp.GetService<ILoggerFactory>() ?? NullLoggerFactory.Instance,
            instrumentation: sp.GetService<IBareWireInstrumentation>())));

        // Register topology so the core bus can deploy it on startup.
        if (options.Topology is not null)
        {
            services.TryAddSingleton(options.Topology);
        }

        // Register endpoint bindings so the core bus can start consume loops.
        List<EndpointBinding> bindings = options.EndpointConfigurations
            .Select(e => new EndpointBinding
            {
                EndpointName = e.QueueName,
                PrefetchCount = e.PrefetchCount,
                ConcurrentMessageLimit = e.ConcurrentMessageLimit,
                Ordering = e.Ordering,
                ConfigureDelayedRedelivery = e.ConfigureDelayedRedelivery,
                Consumers = e.ConsumerRegistrations,
                RawConsumers = e.RawConsumerTypes,
                SagaTypes = e.SagaTypes,
                RetryCount = e.RetryCount,
                RetryInterval = e.RetryInterval,
                DeadLetterExchange = options.Topology?.Queues
                    .FirstOrDefault(q => q.Name == e.QueueName)
                    ?.Arguments?.TryGetValue("x-dead-letter-exchange", out object? dlxObj) == true
                    ? dlxObj as string
                    : null,
                DeadLetterRoutingKey = options.Topology?.Queues
                    .FirstOrDefault(q => q.Name == e.QueueName)
                    ?.Arguments?.TryGetValue("x-dead-letter-routing-key", out object? dlxRkObj) == true
                    ? dlxRkObj as string
                    : null,
                SerializerOverrideType = e.SerializerOverrideType,
                DeserializerOverrideType = e.DeserializerOverrideType,
            })
            .ToList();
        services.TryAddSingleton<IReadOnlyList<EndpointBinding>>(bindings);

        // The probe reads `services` at hosted-service RESOLUTION time (not here), so a call to
        // AddBareWireOutbox after AddBareWireInMemory is still detected — the collection is complete by
        // then even though it is not complete now.
        services.AddHostedService(sp => new InMemoryStartupDiagnostics(
            sp.GetRequiredService<InMemoryTransportOptions>(),
            (sp.GetRequiredService<ITransportAdapter>() as InMemoryTransportAdapter)?.Registry,
            OutboxRegistrationProbe.Inspect(services),
            sp.GetService<IHostEnvironment>(),
            sp.GetService<ILogger<InMemoryStartupDiagnostics>>() ?? NullLogger<InMemoryStartupDiagnostics>.Instance));

        return services;
    }
}
