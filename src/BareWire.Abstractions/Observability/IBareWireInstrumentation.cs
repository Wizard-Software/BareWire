using System.Diagnostics;

namespace BareWire.Abstractions.Observability;

/// <summary>
/// Facade for all BareWire observability operations: distributed tracing, metrics recording,
/// and W3C trace context propagation. Inject this interface into Core components to enable
/// OpenTelemetry instrumentation without coupling Core to the OTel SDK.
/// </summary>
/// <remarks>
/// When <c>BareWire.Observability</c> is not registered, a no-op
/// <c>NullInstrumentation</c> implementation is used automatically —
/// Core operates normally with zero observability overhead.
/// Implementations must be thread-safe and should not throw. The bus catches an exception thrown while it
/// publishes or consumes, logs it and continues without that measurement or span. Repeated failures are logged at
/// most once a minute by the publisher and by each receive endpoint.
/// </remarks>
public interface IBareWireInstrumentation
{
    /// <summary>
    /// Starts a producer span for a publish operation.
    /// The returned <see cref="Activity"/> must be disposed by the caller when the operation completes.
    /// Returns <see langword="null"/> when no listener is attached to the activity source.
    /// </summary>
    /// <param name="messageType">The fully-qualified or short message type name (e.g. <c>OrderCreated</c>).</param>
    /// <param name="destination">The target exchange or topic name.</param>
    /// <param name="messageId">The unique identifier of the message being published.</param>
    /// <returns>A started <see cref="Activity"/> with kind <c>Producer</c>, or <see langword="null"/>.</returns>
    Activity? StartPublishActivity(string messageType, string destination, Guid messageId);

    /// <summary>
    /// Starts a consumer span for a consume operation, restoring the distributed trace context
    /// from the inbound message headers.
    /// The returned <see cref="Activity"/> must be disposed by the caller when the operation completes.
    /// Returns <see langword="null"/> when no listener is attached to the activity source.
    /// </summary>
    /// <param name="messageType">The fully-qualified or short message type name (e.g. <c>OrderCreated</c>).</param>
    /// <param name="endpoint">The receive endpoint or queue name.</param>
    /// <param name="messageId">The unique identifier of the message being consumed.</param>
    /// <param name="headers">
    /// The inbound message headers from which trace context (<c>traceparent</c>, <c>tracestate</c>) is extracted.
    /// When <c>traceparent</c> is absent, the MassTransit <c>MT-Activity-Id</c> header (same W3C format) is used
    /// as the parent instead. A present but invalid <c>traceparent</c> starts a new root span and does not fall back.
    /// </param>
    /// <returns>A started <see cref="Activity"/> with kind <c>Consumer</c>, or <see langword="null"/>.</returns>
    Activity? StartConsumeActivity(
        string messageType,
        string endpoint,
        Guid messageId,
        IReadOnlyDictionary<string, string> headers);

    /// <summary>
    /// Starts an internal span for a SAGA state transition.
    /// The returned <see cref="Activity"/> must be disposed by the caller when the transition completes.
    /// Returns <see langword="null"/> when no listener is attached to the activity source.
    /// </summary>
    /// <param name="sagaType">The SAGA type name (e.g. <c>OrderSaga</c>).</param>
    /// <param name="stateFrom">The state the SAGA is transitioning from.</param>
    /// <param name="stateTo">The state the SAGA is transitioning to.</param>
    /// <param name="correlationId">The SAGA instance correlation identifier.</param>
    /// <returns>A started <see cref="Activity"/> with kind <c>Internal</c>, or <see langword="null"/>.</returns>
    Activity? StartSagaTransitionActivity(string sagaType, string stateFrom, string stateTo, Guid correlationId);

    /// <summary>
    /// Records a successful publish: increments the <c>barewire.messages.published</c> counter
    /// and records a sample in the <c>barewire.message.size</c> histogram.
    /// </summary>
    /// <param name="endpoint">
    /// The routing key the message was published or sent with (an empty string for <c>PublishRawAsync</c>).
    /// Responses sent with <c>RespondAsync</c> use a fixed value instead of the reply queue name.
    /// </param>
    /// <param name="messageType">The fully-qualified or short message type name.</param>
    /// <param name="messageSize">The serialized payload size in bytes.</param>
    void RecordPublish(string endpoint, string messageType, int messageSize);

    /// <summary>
    /// Records a successful consume: increments the <c>barewire.messages.consumed</c> counter
    /// and records samples in the <c>barewire.message.duration</c> and <c>barewire.message.size</c> histograms.
    /// </summary>
    /// <param name="endpoint">The receive endpoint or queue name.</param>
    /// <param name="messageType">The fully-qualified or short message type name.</param>
    /// <param name="durationMs">The end-to-end handler processing time in milliseconds.</param>
    /// <param name="messageSize">The serialized payload size in bytes.</param>
    void RecordConsume(string endpoint, string messageType, double durationMs, int messageSize);

    /// <summary>
    /// Records a processing failure: increments the <c>barewire.messages.failed</c> counter.
    /// </summary>
    /// <param name="endpoint">The receive endpoint or queue name where the failure occurred.</param>
    /// <param name="messageType">The fully-qualified or short message type name.</param>
    /// <param name="errorType">
    /// The exception type name or a short error category (e.g. <c>InvalidOperationException</c>,
    /// <c>DeserializationError</c>).
    /// </param>
    void RecordFailure(string endpoint, string messageType, string errorType);

    /// <summary>
    /// Records a retry attempt: increments the <c>barewire.messages.retried</c> counter.
    /// Call this once per retry attempt performed on the consume pipeline (per-consumer retry
    /// composed via the public retry configurator), before the delay is awaited.
    /// </summary>
    /// <param name="endpoint">The receive endpoint or queue name where the retry occurred.</param>
    /// <param name="messageType">The fully-qualified or short message type name.</param>
    /// <param name="errorType">
    /// The exception type name that triggered the retry (e.g. <c>InvalidOperationException</c>).
    /// </param>
    void RecordRetryAttempt(string endpoint, string messageType, string errorType);

    /// <summary>
    /// Records a dead-letter event: increments the <c>barewire.messages.dead_lettered</c> counter.
    /// Call this when a message is moved to the dead-letter queue after all retries are exhausted.
    /// </summary>
    /// <param name="endpoint">The source endpoint from which the message was dead-lettered.</param>
    /// <param name="messageType">The fully-qualified or short message type name.</param>
    void RecordDeadLetter(string endpoint, string messageType);

    /// <summary>
    /// Adjusts the in-flight message gauge (<c>barewire.messages.inflight</c>) and
    /// the in-flight bytes gauge (<c>barewire.messages.inflight.bytes</c>) by the given deltas.
    /// Pass a positive <paramref name="delta"/> when a message enters the pipeline
    /// and a negative delta when it leaves.
    /// </summary>
    /// <param name="endpoint">The receive endpoint or queue name.</param>
    /// <param name="messageType">The fully-qualified or short message type name.</param>
    /// <param name="delta">The change in message count (+1 on receive, -1 on settle).</param>
    /// <param name="bytesDelta">The change in bytes (+N on receive, -N on settle).</param>
    void RecordInflight(string endpoint, string messageType, int delta, int bytesDelta);

    /// <summary>
    /// Adjusts the publish-pending gauge (<c>barewire.publish.pending</c>) by the given delta.
    /// Reflects the number of messages queued in the bounded outgoing channel awaiting dispatch.
    /// Pass a positive <paramref name="delta"/> when a message is enqueued and a negative delta
    /// when it is dequeued.
    /// </summary>
    /// <param name="endpoint">
    /// The routing key of the pending message (an empty string for <c>PublishRawAsync</c>), or the fixed value
    /// <c>(reply)</c> for a response sent with <c>RespondAsync</c>.
    /// </param>
    /// <param name="delta">The change in pending publish count.</param>
    void RecordPublishPending(string endpoint, int delta);

    /// <summary>
    /// Records a rejected publish: increments the <c>barewire.publish.rejected</c> counter.
    /// Called when the outgoing channel of the bus discards a message because it is full under a drop mode of
    /// <c>PublishFlowControlOptions.FullMode</c>: <c>DropWrite</c> discards the message being written,
    /// <c>DropNewest</c> the newest buffered message and <c>DropOldest</c> the oldest buffered message.
    /// Also called, once per message, when the transport did not confirm a message and the bus will not send it again.
    /// </summary>
    /// <param name="endpoint">
    /// The routing key of the discarded message (an empty string for <c>PublishRawAsync</c>). For a response
    /// (typed or raw, for example sent with <c>RespondAsync</c>) it is the fixed value <c>(reply)</c> in every drop
    /// mode, as for <see cref="RecordPublish"/>.
    /// </param>
    /// <param name="messageType">
    /// Under <c>DropWrite</c>, the type the write path reports to <see cref="RecordPublish"/>: the CLR type name,
    /// or <c>raw</c> for raw payloads. Under <c>DropNewest</c> and <c>DropOldest</c>, the value of the
    /// <c>BW-MessageType</c> header of the discarded message, or <c>unknown</c> when it has none (raw publishes and
    /// messages sent through <c>ISendEndpoint</c>). The header value is also used for a message the transport did not
    /// confirm.
    /// </param>
    void RecordPublishRejected(string endpoint, string messageType);

    /// <summary>
    /// Records an outbound message captured by an <c>IOutboundMessageInterceptor</c>: increments the
    /// <c>barewire.publish.intercepted</c> counter. Captured messages are not counted as regular publishes.
    /// </summary>
    /// <param name="endpoint">The routing key or target of the captured message.</param>
    /// <param name="messageType">The fully-qualified or short message type name.</param>
    /// <remarks>
    /// Default interface member (a no-op) so that adding this member is not a breaking change for
    /// external implementations of <see cref="IBareWireInstrumentation"/>.
    /// </remarks>
    void RecordPublishIntercepted(string endpoint, string messageType) { }

    /// <summary>
    /// Records a message scheduled for delayed redelivery at the given level.
    /// </summary>
    /// <param name="endpoint">The receive endpoint or queue name.</param>
    /// <param name="messageType">The fully-qualified or short message type name.</param>
    /// <param name="level">The one-based delayed redelivery level the message was scheduled for.</param>
    /// <param name="errorType">The exception type name that triggered the redelivery.</param>
    /// <remarks>
    /// Default interface member (a no-op) so that adding this member is not a breaking change for
    /// external implementations of <see cref="IBareWireInstrumentation"/>.
    /// </remarks>
    void RecordDelayedRedelivery(string endpoint, string messageType, int level, string errorType) { }

    /// <summary>
    /// Records a message whose delayed redelivery levels were all used up.
    /// </summary>
    /// <param name="endpoint">The receive endpoint or queue name.</param>
    /// <param name="messageType">The fully-qualified or short message type name.</param>
    /// <param name="errorType">The exception type name of the last failure.</param>
    /// <remarks>
    /// Default interface member (a no-op) so that adding this member is not a breaking change for
    /// external implementations of <see cref="IBareWireInstrumentation"/>.
    /// </remarks>
    void RecordDelayedRedeliveryExhausted(string endpoint, string messageType, string errorType) { }

    /// <summary>
    /// Records a failed attempt to schedule a delayed redelivery.
    /// </summary>
    /// <param name="endpoint">The receive endpoint or queue name.</param>
    /// <param name="reason">A short, low-cardinality reason for the failure (for example <c>timeout</c>).</param>
    /// <remarks>
    /// Default interface member (a no-op) so that adding this member is not a breaking change for
    /// external implementations of <see cref="IBareWireInstrumentation"/>.
    /// </remarks>
    void RecordDelayedRedeliveryFailed(string endpoint, string reason) { }

    /// <summary>
    /// Records a message that was deferred to a later delayed redelivery level instead of being processed.
    /// </summary>
    /// <param name="endpoint">The receive endpoint or queue name.</param>
    /// <param name="reason">A short, low-cardinality reason for the deferral (for example <c>inbox_claim_active</c>).</param>
    /// <remarks>
    /// Default interface member (a no-op) so that adding this member is not a breaking change for
    /// external implementations of <see cref="IBareWireInstrumentation"/>.
    /// </remarks>
    void RecordDelayedRedeliveryDeferred(string endpoint, string reason) { }

    /// <summary>
    /// Injects the W3C trace context (<c>traceparent</c>, <c>tracestate</c>) and any <c>baggage</c> items
    /// from the given <see cref="Activity"/> into the provided outbound message headers dictionary.
    /// Safe to call with a <see langword="null"/> activity — writes nothing in that case.
    /// </summary>
    /// <param name="activity">
    /// The currently active span, typically obtained from <see cref="StartPublishActivity"/>.
    /// May be <see langword="null"/> when no listener is attached.
    /// </param>
    /// <param name="headers">
    /// The mutable outbound message headers dictionary to inject the trace context into.
    /// </param>
    void InjectTraceContext(Activity? activity, IDictionary<string, string> headers);

    /// <summary>
    /// Extracts the W3C trace context from inbound message headers and starts a new
    /// <see cref="Activity"/> as a child of the propagated trace.
    /// Returns <see langword="null"/> when no listener is attached to the activity source.
    /// If no <c>traceparent</c> header is present, the MassTransit <c>MT-Activity-Id</c> header is used as the
    /// parent; if neither is present (or <c>traceparent</c> is present but invalid), starts a new root span.
    /// </summary>
    /// <param name="headers">The inbound message headers to extract trace context from.</param>
    /// <param name="operationName">The span name for the extracted activity.</param>
    /// <returns>A started child <see cref="Activity"/>, or <see langword="null"/>.</returns>
    Activity? ExtractTraceContext(IReadOnlyDictionary<string, string> headers, string operationName);
}
