using BareWire.Abstractions.Configuration;
using BareWire.Abstractions.Topology;
using BareWire.Abstractions.Exceptions;
using BareWire.Transport.RabbitMQ.Configuration;
using BareWire.Transport.RabbitMQ.Topology;
using RabbitMQ.Client;

namespace BareWire.Transport.RabbitMQ;

internal sealed class RabbitMqTransportOptions
{
    public string ConnectionString { get; set; } = string.Empty;

    public bool AutomaticRecoveryEnabled { get; set; } = true;

    public TimeSpan NetworkRecoveryInterval { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>
    /// How long a consumer may wait for automatic recovery (after its channel was shut down by a lost connection)
    /// before its endpoint is reported as degraded by the bus health check and a warning is logged.
    /// <see langword="null"/> uses <see cref="EffectiveRecoveryHealthTimeout"/>'s default.
    /// </summary>
    public TimeSpan? RecoveryHealthTimeout { get; set; }

    /// <summary>
    /// <see cref="RecoveryHealthTimeout"/> when set; otherwise three <see cref="NetworkRecoveryInterval"/>s, but at
    /// least 30 seconds, so a recovery that only needs a few attempts never raises an alarm.
    /// </summary>
    public TimeSpan EffectiveRecoveryHealthTimeout =>
        RecoveryHealthTimeout ?? TimeSpan.FromTicks(Math.Max(
            NetworkRecoveryInterval.Ticks > long.MaxValue / 3 ? long.MaxValue : NetworkRecoveryInterval.Ticks * 3,
            TimeSpan.FromSeconds(30).Ticks));

    public string DefaultExchange { get; set; } = string.Empty;

    /// <summary>
    /// Optional username override. When set, overrides any username embedded in <see cref="ConnectionString"/>.
    /// Applies to the transport connection and to the connection of the request client factory.
    /// </summary>
    public string? UsernameOverride { get; set; }

    /// <summary>
    /// Optional password override. When set, overrides any password embedded in <see cref="ConnectionString"/>.
    /// Applies to the transport connection and to the connection of the request client factory.
    /// Never logged or included in diagnostic output.
    /// </summary>
    public string? PasswordOverride { get; set; }

    /// <summary>
    /// Fluent TLS configuration callback. When set, takes precedence over <see cref="SslOptions"/>.
    /// </summary>
    public Action<ITlsConfigurator>? ConfigureTls { get; set; }

    /// <summary>
    /// Raw <see cref="SslOption"/> for backward compatibility.
    /// Prefer <see cref="ConfigureTls"/> for new code.
    /// </summary>
    public SslOption? SslOptions { get; set; }

    /// <summary>
    /// Maximum time to wait when establishing a connection to the RabbitMQ broker.
    /// Applied as a timeout on <see cref="System.Threading.SemaphoreSlim.WaitAsync(TimeSpan)"/>
    /// in the request-client factory. Defaults to 30 seconds.
    /// </summary>
    public TimeSpan ConnectionTimeout { get; set; } = TimeSpan.FromSeconds(30);

    public bool DeferEnabled { get; set; }

    public int DeferDelayMs { get; set; } = 30_000;

    /// <summary>
    /// Opt-in guaranteed-routing mode for the send/publish path (<c>SendBatchAsync</c>).
    /// When <see langword="true"/>, messages are published with the AMQP <c>mandatory</c> flag set,
    /// so a publication the broker accepts but cannot route to any queue (topology drift, missing
    /// binding/queue, wrong routing key) is reported as <c>SendResult.IsConfirmed = false</c> instead
    /// of being silently dropped while reporting success. Default <see langword="false"/> preserves the
    /// historical behavior bit-for-bit (publish with <c>mandatory: false</c>; an unroutable message is
    /// reported as confirmed). Set via <see cref="BareWire.Abstractions.Configuration.IRabbitMqConfigurator.GuaranteedRouting"/>.
    /// </summary>
    public bool GuaranteedRouting { get; set; }

    /// <summary>
    /// How long to wait for the broker to confirm a message republished for delayed redelivery.
    /// Defaults to 5 seconds; the allowed range is (0, 60 s]. Set via
    /// <see cref="IRabbitMqConfigurator.DelayedRedeliveryConfirmTimeout"/>.
    /// </summary>
    public TimeSpan DelayedRedeliveryConfirmTimeout { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>
    /// The accumulated topology declaration produced by <see cref="IRabbitMqConfigurator.ConfigureTopology"/>.
    /// <see langword="null"/> when no topology was configured.
    /// </summary>
    public TopologyDeclaration? Topology { get; set; }

    /// <summary>
    /// Snapshot of the delayed-redelivery declarations recorded by <see cref="IRabbitMqConfigurator.ConfigureTopology"/>
    /// (<c>DeclareDelayedRedelivery</c>). The adapter uses it to validate the topology the bus starts with.
    /// </summary>
    internal IReadOnlyList<DelayedRedeliveryDeclaration> DelayedRedeliveryDeclarations { get; set; } = [];

    /// <summary>
    /// The accumulated receive endpoint configurations produced by
    /// <see cref="IRabbitMqConfigurator.ReceiveEndpoint"/>.
    /// </summary>
    public IReadOnlyList<RabbitMqEndpointConfiguration> EndpointConfigurations { get; set; } = [];

    /// <summary>
    /// The header mapping configurator produced by <see cref="IRabbitMqConfigurator.ConfigureHeaderMapping"/>.
    /// <see langword="null"/> when no custom header mapping was configured.
    /// </summary>
    public RabbitMqHeaderMappingConfigurator? HeaderMappingConfigurator { get; set; }

    /// <summary>
    /// Explicit routing key mappings produced by <see cref="IRabbitMqConfigurator.MapRoutingKey{T}"/>.
    /// <see langword="null"/> when no custom routing key mappings were configured.
    /// </summary>
    public IReadOnlyDictionary<Type, string>? RoutingKeyMappings { get; set; }

    /// <summary>
    /// Explicit type→exchange mappings produced by <see cref="IRabbitMqConfigurator.MapExchange{T}"/>.
    /// <see langword="null"/> when no explicit exchange mappings were configured.
    /// </summary>
    public IReadOnlyDictionary<Type, string>? ExchangeMappings { get; set; }

    /// <summary>
    /// Resolved publish-style request registrations produced by
    /// <see cref="IRabbitMqConfigurator.PublishRequest{T}()"/> and its overload.
    /// <see langword="null"/> when no publish-style request types were registered.
    /// Validation of these mappings (topology presence, Fanout exchange type) is performed separately.
    /// </summary>
    public IReadOnlyDictionary<Type, Configuration.PublishRequestRegistration>? PublishRequestMappings { get; set; }

    /// <summary>
    /// Config-time-only diagnostic snapshot of divergent per-type publish-routing overwrites detected
    /// while the fluent configurator ran (the same message type receiving a different exchange or
    /// routing key from two registration paths). <see langword="null"/> when no divergence occurred.
    /// Emitted as DEFAULT-ON warnings by the transport adapter at startup. Never affects runtime
    /// resolution — last-call-wins applies regardless.
    /// </summary>
    public IReadOnlyList<Configuration.PublishRoutingDivergence>? PublishRoutingDivergences { get; set; }

    public void Validate()
    {
        if (string.IsNullOrEmpty(ConnectionString))
        {
            throw new BareWireConfigurationException(
                optionName: nameof(ConnectionString),
                optionValue: ConnectionString,
                expectedValue: "A non-empty RabbitMQ connection string (e.g. amqp://guest:guest@localhost:5672/)");
        }

        if (RecoveryHealthTimeout is { } recoveryHealthTimeout && recoveryHealthTimeout <= TimeSpan.Zero)
        {
            throw new BareWireConfigurationException(
                optionName: nameof(RecoveryHealthTimeout),
                optionValue: recoveryHealthTimeout.ToString(),
                expectedValue: "A positive TimeSpan");
        }

        ValidateDelayedRedeliveryConfirmTimeout(DelayedRedeliveryConfirmTimeout);
    }

    /// <summary>
    /// The single rule for the delayed-redelivery confirm timeout: greater than zero and at most 60 seconds.
    /// Shared by the fluent configurator and <see cref="Validate"/>.
    /// </summary>
    internal static void ValidateDelayedRedeliveryConfirmTimeout(TimeSpan timeout)
    {
        if (timeout <= TimeSpan.Zero || timeout > TimeSpan.FromSeconds(60))
        {
            throw new BareWireConfigurationException(
                optionName: nameof(DelayedRedeliveryConfirmTimeout),
                optionValue: timeout.ToString(),
                expectedValue: "a positive TimeSpan not greater than 60 seconds: (0, 60 s]");
        }
    }
}
