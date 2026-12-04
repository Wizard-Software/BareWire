namespace BareWire.Abstractions.Configuration;

/// <summary>
/// Transport-agnostic description of a receive endpoint: queue name, prefetch settings,
/// and the consumer registrations that should be dispatched for inbound messages.
/// Registered in DI by the transport package and consumed by the core bus startup.
/// </summary>
public sealed class EndpointBinding
{
    /// <summary>Gets the transport queue / endpoint name to consume from.</summary>
    public required string EndpointName { get; init; }

    /// <summary>Gets the prefetch count that maps to <see cref="FlowControlOptions.MaxInFlightMessages"/>.</summary>
    public int PrefetchCount { get; init; } = 16;

    /// <summary>
    /// Gets the cross-key concurrency cap (number of parallel dispatch lanes) for the local partitioned
    /// dispatch layer. This becomes load-bearing only when <see cref="Ordering"/> is non-null (per-key
    /// ordering ON); with per-key ordering OFF the consume pump stays strictly sequential and this value
    /// has no effect (pre-per-key-ordering behavior is preserved byte-for-byte).
    /// </summary>
    public int ConcurrentMessageLimit { get; init; } = 8;

    /// <summary>
    /// Gets the per-key consumer-ordering configuration for this endpoint, or <see langword="null"/> when
    /// no <c>OrderedBy</c> call was made (per-key ordering OFF — the default). Exposed as the shared
    /// read-only <see cref="IConsumerOrderingConfiguration"/> so the transport-agnostic dispatch engine
    /// reads it without downcasting to a transport-local carrier type.
    /// </summary>
    public IConsumerOrderingConfiguration? Ordering { get; init; }

    /// <summary>Gets the consumer registrations for this endpoint.</summary>
    public IReadOnlyList<ConsumerRegistration> Consumers { get; init; } = [];

    /// <summary>Gets the raw consumer types registered on this endpoint.</summary>
    public IReadOnlyList<Type> RawConsumers { get; init; } = [];

    /// <summary>Gets the saga state machine types registered on this endpoint.</summary>
    public IReadOnlyList<Type> SagaTypes { get; init; } = [];

    /// <summary>
    /// Gets the number of retry attempts for failed message processing. Zero means no retry.
    /// The value must be between 0 and 100; a larger value makes the bus fail to start with a configuration error.
    /// </summary>
    public int RetryCount { get; init; }

    /// <summary>
    /// Gets the interval between retry attempts. When <see cref="RetryCount"/> is greater than zero the interval
    /// must be between zero and one hour; any other value makes the bus fail to start with a configuration error.
    /// </summary>
    public TimeSpan RetryInterval { get; init; } = TimeSpan.Zero;

    /// <summary>
    /// Gets a value indicating whether the underlying queue declares a dead-letter exchange.
    /// When <see langword="false"/> and a message is NACKed, the message will be permanently lost.
    /// This value is set by the transport based on declared topology and may not reflect
    /// broker-side configuration made outside the application.
    /// </summary>
    /// <remarks>
    /// Derived from <see cref="DeadLetterExchange"/>: <see langword="true"/> when it is a non-empty name, or
    /// when it is empty (the broker's default exchange) and <see cref="DeadLetterRoutingKey"/> names a queue
    /// other than <see cref="EndpointName"/>. An empty name without a routing key, or with the endpoint's own
    /// queue name, would dead-letter the message back into the source queue, so it does not count as
    /// configured. Kept for backward compatibility.
    /// </remarks>
    public bool HasDeadLetterExchange =>
        DeadLetterExchange is { Length: > 0 }
        || (DeadLetterExchange is not null
            && DeadLetterRoutingKey is { Length: > 0 } routingKey
            && !string.Equals(routingKey, EndpointName, StringComparison.Ordinal));

    /// <summary>
    /// Gets the name of the dead-letter exchange configured on the underlying queue via the
    /// <c>x-dead-letter-exchange</c> queue argument, or <see langword="null"/> when no DLX is
    /// declared. An empty string is the broker's default exchange: it is a valid, configured DLX that
    /// routes by <see cref="DeadLetterRoutingKey"/> to the queue of that name. Used by the per-key
    /// poison contract to route parked messages durably.
    /// </summary>
    public string? DeadLetterExchange { get; init; }

    /// <summary>
    /// Gets the routing key used when publishing to <see cref="DeadLetterExchange"/>, derived from
    /// the <c>x-dead-letter-routing-key</c> queue argument. When <see langword="null"/>, the
    /// endpoint name (queue name) is used as the routing key — matching RabbitMQ DLX default
    /// semantics (the original routing key is preserved when no explicit DLX routing key is set).
    /// </summary>
    public string? DeadLetterRoutingKey { get; init; }

    /// <summary>Gets the optional per-endpoint serializer type override. Null means use global.</summary>
    public Type? SerializerOverrideType { get; init; }

    /// <summary>Gets the optional per-endpoint deserializer type override. Null means use global.</summary>
    public Type? DeserializerOverrideType { get; init; }

    /// <summary>
    /// Gets the optional, default-off (<see langword="null"/>) deferred configuration of delayed redelivery
    /// (second-level retry) for this endpoint, expressed as an <see cref="Action{T}"/> over the public
    /// <see cref="IDelayedRedeliveryConfigurator"/> fluent contract. <see langword="null"/> means the feature
    /// is off for this endpoint. The core materializes the delegate at startup.
    /// </summary>
    public Action<IDelayedRedeliveryConfigurator>? ConfigureDelayedRedelivery { get; init; }

    /// <summary>
    /// Creates a copy of this <see cref="EndpointBinding"/> with <see cref="Consumers"/> replaced by
    /// <paramref name="consumers"/> and every other <see langword="init"/>-only property preserved
    /// unchanged. Used by the core's start-up <c>ConsumerDefinition&lt;TConsumer&gt;</c> discovery to
    /// materialize merged consumer registrations without a <c>record</c>-style <c>with</c> expression
    /// (this type is a plain <see langword="sealed class"/>, not a <see langword="record"/>).
    /// </summary>
    /// <param name="consumers">The replacement consumer registrations for this endpoint.</param>
    /// <returns>A new <see cref="EndpointBinding"/> instance carrying <paramref name="consumers"/>.</returns>
    internal EndpointBinding WithConsumers(IReadOnlyList<ConsumerRegistration> consumers) => new()
    {
        EndpointName = EndpointName,
        PrefetchCount = PrefetchCount,
        ConcurrentMessageLimit = ConcurrentMessageLimit,
        Ordering = Ordering,
        Consumers = consumers,
        RawConsumers = RawConsumers,
        SagaTypes = SagaTypes,
        RetryCount = RetryCount,
        RetryInterval = RetryInterval,
        DeadLetterExchange = DeadLetterExchange,
        DeadLetterRoutingKey = DeadLetterRoutingKey,
        SerializerOverrideType = SerializerOverrideType,
        DeserializerOverrideType = DeserializerOverrideType,
        ConfigureDelayedRedelivery = ConfigureDelayedRedelivery,
    };

    /// <summary>
    /// Creates a copy of this <see cref="EndpointBinding"/> with <see cref="Consumers"/> replaced and the
    /// endpoint-level settings a <c>ConsumerDefinition&lt;TConsumer&gt;</c> applied through the <c>endpoint</c>
    /// argument of its <c>Configure</c> method materialized in — prefetch, concurrency, the scalar retry
    /// count/interval, and the per-endpoint serializer/deserializer overrides. Every other
    /// <see langword="init"/>-only property is preserved unchanged. Used by the core's start-up discovery so
    /// endpoint-level definition settings are honoured rather than dropped.
    /// </summary>
    /// <param name="consumers">The replacement consumer registrations for this endpoint.</param>
    /// <param name="prefetchCount">The (possibly overridden) prefetch count.</param>
    /// <param name="concurrentMessageLimit">The (possibly overridden) cross-key concurrency cap.</param>
    /// <param name="retryCount">The (possibly overridden) endpoint retry attempt count.</param>
    /// <param name="retryInterval">The (possibly overridden) endpoint retry interval.</param>
    /// <param name="serializerOverrideType">The (possibly overridden) per-endpoint serializer type, or <see langword="null"/>.</param>
    /// <param name="deserializerOverrideType">The (possibly overridden) per-endpoint deserializer type, or <see langword="null"/>.</param>
    /// <returns>A new <see cref="EndpointBinding"/> carrying the merged consumers and endpoint settings.</returns>
    internal EndpointBinding WithConsumersAndEndpointSettings(
        IReadOnlyList<ConsumerRegistration> consumers,
        int prefetchCount,
        int concurrentMessageLimit,
        int retryCount,
        TimeSpan retryInterval,
        Type? serializerOverrideType,
        Type? deserializerOverrideType) => new()
    {
        EndpointName = EndpointName,
        PrefetchCount = prefetchCount,
        ConcurrentMessageLimit = concurrentMessageLimit,
        Ordering = Ordering,
        Consumers = consumers,
        RawConsumers = RawConsumers,
        SagaTypes = SagaTypes,
        RetryCount = retryCount,
        RetryInterval = retryInterval,
        DeadLetterExchange = DeadLetterExchange,
        DeadLetterRoutingKey = DeadLetterRoutingKey,
        SerializerOverrideType = serializerOverrideType,
        DeserializerOverrideType = deserializerOverrideType,
        ConfigureDelayedRedelivery = ConfigureDelayedRedelivery,
    };
}
