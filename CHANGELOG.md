# Changelog

All notable changes to this project will be documented in this file.

The format is based on [Keep a Changelog](https://keepachangelog.com/en/1.1.0/),
and this project adheres to [Semantic Versioning](https://semver.org/spec/v2.0.0.html).

## [Unreleased]

## [3.2.0] - 2026-12-13

### Added

- Delayed redelivery (second-level retry): `UseDelayedRedelivery` on a receive endpoint, or on the consumer of an endpoint with a single consumer, sends a message that failed all its in-process retries back to the endpoint after a longer delay, level by level, instead of dead-lettering it at once. `Intervals` sets the levels (1 to 20, required), `Handle<TException>()` and `Ignore<TException>()` choose the failures, and `FullRetryEachCycle()` repeats the full in-process retry on every cycle instead of a single attempt. Delivery is at-least-once. Supported on RabbitMQ and the in-memory transport; on the other transports it is rejected with `BareWireConfigurationException`
- RabbitMQ transport: `DeclareDelayedRedelivery` in the topology declares one durable quorum level queue per interval (`{queue}.delayed-redelivery.{interval}`), optionally limited with `MaxLength` / `MaxLengthBytes`. No scheduler or broker plugin is needed. The original message is acknowledged only after the broker has confirmed its copy; the wait is bounded by `DelayedRedeliveryConfirmTimeout` (5 s by default, at most 60 s)
- In-memory transport: delayed redelivery holds the copy in process memory, so it is lost on restart. A pending copy keeps its slot of `QueueCapacity`, and at most 1024 copies are pending per transport
- Outbox: on an endpoint with delayed redelivery, a redelivered copy that meets an active inbox claim of the same message is deferred, at most 10 times per level, instead of being acknowledged
- Request client: `IRequestClient<T>.GetResponseAsync<TResponse>(request, timeout, cancellationToken)` sets the time limit of a single request, shorter or longer than the default 30 s, without a `CancellationTokenSource` in the caller's code. It throws `RequestTimeoutException` when the time is up and `OperationCanceledException` when the token is cancelled. On RabbitMQ the request message expires in the broker after the same time. Existing implementations of the interface keep compiling. ([#96](https://github.com/Wizard-Software/BareWire/issues/96))
- Docs: a Delayed Redelivery article covering configuration, level queue limits, delivery guarantees, the inbox and endpoints with several consumers, transport support and operator checks.
- Docs: an Experimental Diagnostics page, the target of the help link of experimental diagnostics such as `BWEXP0043`.
- Samples: `BareWire.Samples.DelayedRedelivery`, a RabbitMQ sample of `UseDelayedRedelivery` with short intervals (2 s / 4 s / 6 s). A consumer rides out a simulated carrier outage across the redelivery levels, and a shipment whose outage outlasts every level lands in the dead-letter queue. It runs from the samples AppHost and has an end-to-end smoke test.
- Outbox: when an endpoint uses `UseDelayedRedelivery`, bus start now validates the delayed redelivery schedule against the inbox settings. Every level must be at least `InboxLockTimeout + max(5 s, 10 %)` (35 s with the defaults) and the schedule total must stay below `InboxRetention`; otherwise `StartAsync` fails with `BareWireConfigurationException`. A bus without such an endpoint is not affected. A shorter schedule requires lowering `InboxLockTimeout`
- Observability: delayed redelivery metrics `barewire.messages.redelivery_scheduled`, `barewire.messages.redelivery_exhausted`, `barewire.messages.redelivery_failed` and `barewire.messages.redelivery_deferred`, plus `barewire.redelivery.outcome` / `barewire.redelivery.reason` / `error.type` attributes on the `delayed_redelivery` span
- RabbitMQ transport: the experimental `NativeDeliveryTime` delayed redelivery strategy (`BWEXP0043`) now republishes the copy to the quorum endpoint queue with `x-opt-delivery-time` instead of a level queue, with no whole-second or level-queue-name checks. On RabbitMQ 4.4.1 the broker confirmed delays up to 4 294 907 295 ms and did not deliver them early within the observation window; the strategy stays experimental until it is covered by a test in CI
- RabbitMQ transport: startup topology validation for delayed redelivery. When a receive endpoint with consumers uses `UseDelayedRedelivery`, `StartAsync` fails with `BareWireConfigurationException` (the bus stays stopped) when the endpoint has no `DeclareDelayedRedelivery`, its intervals differ from the declared ones, the declared endpoint queue uses `x-overflow: drop-head`, or a level queue the bus does not deploy itself is missing on the broker (passive declare; on RabbitMQ 4.3.1 and later this needs `configure`, `write` or `read` on the level queue). Level queue names are reserved for the transport: an endpoint named like a level queue, a level queue declared twice or differently, an exchange binding to a level queue or a dead-letter route into one through the default exchange is rejected, also for topology registered outside `AddBareWireRabbitMq`. A classic or DLX-less quorum endpoint queue and level queues without `MaxLength` / `MaxLengthBytes` are logged as warnings

### Changed

- RabbitMQ transport: consuming and publishing now use separate connections (`BareWire-consume` and `BareWire-publish`), so acknowledgements keep flowing while the broker blocks publishing. **Behavior change:** each bus holds two broker connections instead of one; check the connection limits of the broker and of the user
- RabbitMQ and in-memory request clients: the request timeout (also the default 30 s) now covers the whole `GetResponseAsync` call, including sending the request. **Behavior change:** the time used to start only after the request was sent, so a call could last longer than its timeout; now it ends at the timeout with `RequestTimeoutException` ([#96](https://github.com/Wizard-Software/BareWire/issues/96))
- RabbitMQ transport: `RabbitMQ.Client` is upgraded from 7.2.1 to 7.3.0, which is also the new minimum version of `BareWire.Transport.RabbitMQ`. **Behavior change:** a connection with an `amqps://` URI and no TLS configuration now verifies that the broker certificate is issued for the host name in the URI; before, a trusted certificate issued for any host was accepted (GHSA-7xr9-fg47-hh5x). If such a connection now fails, reissue the certificate or use the host name it contains. Connections configured with `UseTls`, `ConfigureTls` or `SslOptions` keep their own settings. The warning logged for such a URI now says that TLS is used with the client's defaults
- RabbitMQ transport: `PublishAsync<T>` now throws `BareWireConfigurationException` right away when no exchange is configured for the message type (no `BW-Exchange` header, no `MapExchange<T>` mapping and no `DefaultExchange`). The message names the type and the ways to fix it. **Behavior change:** such a publish used to complete, and the message was lost later in the background with only log entries. A consumer that publishes an unmapped type now fails, so its message is retried or dead-lettered instead of being acknowledged. ([#94](https://github.com/Wizard-Software/BareWire/issues/94))
- RabbitMQ transport: a message published with `PublishAsync` or `SendAsync` that the broker refuses with a nack (for example because a queue with `x-overflow: reject-publish` is full) is now sent again, with at most 3 attempts per batch and 1 s and 2 s between them. The messages behind it wait, so the publish order is kept; confirmed messages are not sent again. **Behavior change:** such a message can be delivered twice when another queue bound to the exchange accepted it, and it delays other publishes of the bus by up to 3 s per batch
- RabbitMQ transport: the bus now opens both connections (`BareWire-consume` and `BareWire-publish`) in `StartAsync` instead of on first use. **Behavior change:** a bus with at least one receive endpoint with consumers that uses delayed redelivery fails `StartAsync` with `BareWireTransportException` when the broker is unreachable (the bus stays stopped and the connection opened by the attempt is closed); other buses log a warning after a failure or after `DelayedRedeliveryConfirmTimeout` and keep opening a missing connection on first use. Cancelling `StartAsync` always surfaces as `OperationCanceledException`. Every bus now holds both connections from start, also a service that only publishes or only consumes

### Fixed

- RabbitMQ request client: `GetResponseAsync` could hang far past its timeout, and ignored a cancelled token, when the broker did not answer while the request was being sent, for example while a memory or disk alarm blocked the connection. It now ends at the timeout or on cancellation ([#96](https://github.com/Wizard-Software/BareWire/issues/96))
- RabbitMQ request client: the error about too many pending requests always reported a limit of 0. It now reports the real limit
- RabbitMQ transport: one message without an exchange failed its whole batch. The error did not name the message and was treated as a connection failure, so the bus retried the batch up to 10 times (about 2.5 minutes, during which nothing else was published), sent the messages before the faulty one again on every attempt and never sent those after it. Now only the faulty message is rejected, with an error log that names its type and routing key. ([#94](https://github.com/Wizard-Software/BareWire/issues/94))
- Core: the bus ignored messages the transport reported as not confirmed, so a message nacked by RabbitMQ or not persisted by Kafka was lost without any log entry. The bus now logs an error with the message type and routing key and counts every such message in `barewire.publish.rejected`, for all transports
- Observability: the RabbitMQ and in-memory request clients did not report `barewire.messages.published` and `barewire.message.size`, and `ISendEndpoint.SendAsync` / `SendRawAsync` (and `RespondAsync`) reported no publish at all while their messages were taken off `barewire.publish.pending` and the pending byte counter, so both fell below zero, which weakened `MaxPendingBytes` and suppressed the 90% health alert. All of them now report the metrics; responses sent with `RespondAsync` are counted under the fixed `endpoint` tag `(reply)`, also in `barewire.publish.pending`, instead of the per-client reply queue name (#95). **Behavior change:** `SendAsync`, `SendRawAsync` and `RespondAsync` now wait for the `PublishFlowControlOptions.MaxPendingBytes` budget (with `FullMode = Wait`) like `PublishAsync`. A `RespondAsync` or send that waits on the budget inside a consumer handler keeps that handler's concurrency slot occupied until the outgoing channel drains. Sending through an endpoint obtained before `DisposeAsync` of the bus now throws `ObjectDisposedException`.
- Build: the Aspire packages used by the test and sample AppHosts are upgraded from 13.1.3 to 13.6.5, which fixes a critical and a high severity advisory (CVE-2026-118740, CVE-2026-120006). The NuGet audit no longer fails the Release build.
- Samples: the consumer routing keys, competing responders and consumer definition showcase samples declared non-durable, non-exclusive queues. RabbitMQ 4.3, the broker image that Aspire 13.6.5 starts, rejects such queues by default, so the samples failed to start their topology. Their queues are now durable (and still auto-delete where they were). The RabbitMQ article and the `DeclareTopology` XML docs describe the broker restriction
- Docs: the outbox article no longer claims that each consumer is deduplicated independently. The RabbitMQ article gives the longest delayed redelivery interval as 4 294 967 seconds, and `DeclareDelayedRedelivery` no longer requires distinct intervals for `NativeDeliveryTime` in its XML docs and the transport README.
- Docs: the XML docs of `PublishAsync`, `PublishRawAsync`, `SendAsync`, `SendRawAsync` and `RespondAsync` claimed that the returned task completes when the transport has accepted the message. It completes when the bus has accepted the message for sending. A raw payload is not copied, so its buffer must not be changed or returned to a pool after a successful `PublishRawAsync` or `SendRawAsync`.
- RabbitMQ transport: a bus batch published while the broker blocked the publish connection (`connection.blocked`, raised by a memory or disk alarm) failed every attempt on the channel-open timeout and was dropped after the 10 send attempts, so the messages were lost. The adapter now tracks `connection.blocked` / `connection.unblocked` of the publish connection, logs each transition once (`Warning` with the broker's reason, then `Information`) and makes `SendBatchAsync` wait for the unblock, bounded only by the caller's cancellation, without consuming send attempts; a publish interrupted by the block resumes after the unblock, so a message in flight can be delivered twice but is not lost. A consumer that publishes through the bus stalls while the alarm lasts, through the bounded outgoing channel. Other failures still follow the retry limit
- Shutdown no longer waits without limit for the publish drain: the bus gives all remaining batches one 30-second drain deadline, so a stop during a blocked RabbitMQ publish connection returns; batches still unsent at the deadline are logged at `Error` and not delivered. The background close of a publish channel abandoned because of a broker block is bounded by the adapter's shutdown step timeout
- Middleware registered with `IBusConfigurator.AddMiddleware<T>()` (including the built-in partitioner middleware added by `AddPartitionerMiddleware`) never ran for received messages: it was only wired into a pipeline that the receive path does not use. It now runs for every message on every receive endpoint (sequential, ordered and delayed redelivery endpoints, also for redelivered copies). Order, outermost first: middleware added with `AddMiddleware<T>()` in registration order, then scoped `IMessageMiddleware` services from DI, then endpoint retry and dead-letter handling, then the consumers. It runs once per delivered message, not once per retry attempt. **Behavior change:** middleware that was registered but silently ignored before now takes effect; the registered instance is a singleton shared by all endpoints and must be thread-safe
- An empty dead-letter exchange (`x-dead-letter-exchange` set to `""`, the RabbitMQ default exchange used together with `x-dead-letter-routing-key`) was treated as no dead-letter exchange: every Nack or Reject on such a queue logged a false "message lost" warning and recorded a drop, and the per-key poison path rejected the message as lost instead of parking it. `EndpointBinding.HasDeadLetterExchange` is now also `true` for an empty name whose `x-dead-letter-routing-key` names a queue other than the endpoint's own; an empty name without a routing key, or one routing back to the source queue, still counts as no dead-letter exchange
- RabbitMQ transport: the delayed redelivery startup check rejected only an explicit `x-overflow: drop-head` on the declared endpoint queue. A queue with `x-max-length` or `x-max-length-bytes` and no `x-overflow` passed, although the broker then defaults to `drop-head` and a full queue silently drops the oldest redelivered copy. Such a queue now fails `StartAsync` with `BareWireConfigurationException` (`{endpoint}.x-overflow`); set `x-overflow` to `reject-publish` or `reject-publish-dlx`
- RabbitMQ transport: `MapHeader`, `MapCorrelationId` and `MapMessageType` accepted a mapping onto the broker-interpreted AMQP headers `x-opt-delivery-time`, `CC` and `BCC`. A value a publisher set under such a name was restored on receive and written back onto the delayed redelivery copy, so the copy could be routed to extra queues or delayed by the broker differently from its level. These mappings are now rejected with `BareWireConfigurationException`, in any letter case, and so are mappings onto the headers the broker writes itself (`x-death`, `x-first-death-*`, `x-last-death-*`, `x-delivery-count`, `x-received-from`), which a producer could otherwise use to falsify the broker's dead-letter history and delivery count on the copy
- Observability: the RabbitMQ request client never created the `barewire.responses.dropped_as_late` counter when it came from `AddBareWireRabbitMq`; only clients constructed directly had it. The request client factory now receives the `BareWire` meter from the host's `IMeterFactory`, so the counter reports late and duplicate responses dropped under competing responders. Without a registered `IMeterFactory` nothing changes.
- Core: the bus kept every send endpoint returned by `GetSendEndpoint`, and `RespondAsync` asks for an address taken from the incoming request for every response: a `queue://` reply queue named by the sender, with its own `correlation-id` query on the AMQP `ReplyTo` path. The bus therefore held one more endpoint per response, or per reply queue name a sender chose, for its whole lifetime. Send endpoints for `queue://` addresses and for addresses with a query string are no longer cached; each call returns a new endpoint for the requested address. Other addresses without a query are still cached once per address.
- Core: with `PublishFlowControlOptions.FullMode` set to `DropWrite`, `DropNewest` or `DropOldest`, a message discarded by the full outgoing channel stayed in `barewire.publish.pending` and in the pending byte counter forever, `barewire.publish.rejected` was never reported, and `DropWrite` counted the discarded message in `barewire.messages.published`. A publish, send or response called with an already-cancelled token, cancelled while waiting for space in the outgoing channel, or still waiting when the bus was disposed, leaked the same way and kept its share of the `MaxPendingBytes` budget. Both now leave the pending counters; discarded messages are reported in `barewire.publish.rejected`, a discarded response under the fixed `endpoint` tag `(reply)`, and a message discarded by `DropWrite` is no longer counted as published. With `FullMode = Wait`, publishers blocked on a full outgoing channel wait in arrival order (FIFO), and the publisher loop takes their messages into the batch it is building, so a batch can reach 64 messages even when `MaxPendingPublishes` is smaller. A publish blocked this way allocates the same with a long-lived cancellable token shared by many publishes as with `CancellationToken.None`, apart from the first publishes that wait on that token. A separate token for each publish costs about 145 bytes more, which keeps a small raw publish below the 768-byte target. With the in-memory transport, `StopAsync` waits for publishers already blocked on the full channel or waiting for the `MaxPendingBytes` budget, until its drain timeout elapses or its token is cancelled. With the broker transports `StopAsync` does not wait for blocked publishers. A publish still blocked when the bus closes fails with `ChannelClosedException`.
- Core: disposing the bus while the publisher loop was running could report a late publish as successful although its message was never sent, and a publisher waiting for the `MaxPendingBytes` budget could stay blocked forever. `DisposeAsync` now completes the outgoing channel before it cancels the loop, and wakes the waiting publishers. With `FullMode = Wait`, a publish still in progress at that point either has its message accepted, and the running loop still hands it to the transport, or fails with `ChannelClosedException` (`OperationCanceledException` when its own token is cancelled first). As before, a successful publish means that the message was accepted, not delivered. A message is lost, and the failure is logged, when its send fails for good, or when the bus closes before it was sent and its final send fails. The final sends share a 30-second limit and are not retried.
- Core: with `FullMode = Wait`, a message larger than `PublishFlowControlOptions.MaxPendingBytes` waited for the byte budget forever, without an exception or a log entry, and could keep smaller messages behind it waiting although nothing was pending. Such a message now waits until no other message is pending and is then sent. **Behavior change:** `MaxPendingPublishes` and `MaxPendingBytes` must be greater than zero; creating the bus, and so starting the host, fails with `BareWireConfigurationException` otherwise.
- Core: with `FullMode = Wait` and an exhausted `MaxPendingBytes` budget, every sent batch admitted only one waiting publisher, even when it had freed enough bytes for all of them, so batches stayed small and publishers waited much longer than necessary. One batch now admits every waiting publisher that fits. A steady flow of small messages can also no longer keep a large message waiting without a limit: a waiting publisher that still does not fit after bytes were freed goes before the others. With a transport that answers almost at once, publishing on an exhausted budget is somewhat slower than before.
- Core: above 90% of `MaxPendingPublishes` or `MaxPendingBytes` the back-pressure warning was logged for every published message, so an overload flooded the log, and checking it took the lock of the outgoing channel on every publish. `PublishRawAsync` never logged it. **Behavior change:** the warning is now logged once when a limit reaches 90%, also by `PublishRawAsync`, and again only after the backlog has fallen below 80%. The backlog now includes messages blocked on a full channel, the batch being sent and the bytes of publishers waiting for the `MaxPendingBytes` budget, so it can exceed 100%, and the warning also appears when publishers wait although less than 90% of the budget is used.
- Core: an exception thrown by the instrumentation (for example by a `MeterListener`, an `ActivityListener` or a custom `IBareWireInstrumentation`) or by a logging provider during a publish reached the publisher or the publisher loop. The message bytes then stayed in the `MaxPendingBytes` budget for good, or the loop ended and nothing more was sent until the bus was disposed. The bus now catches these exceptions, logs instrumentation failures as a warning at most once a minute (exception type only) and keeps publishing. **Behavior change:** such an exception no longer reaches the caller of `PublishAsync`, `SendAsync` or `RespondAsync`.
- Core: an exception thrown by the instrumentation or a logging provider while a message was consumed changed its settlement. Thrown while a success was recorded, it settled the already processed message with `Nack`; thrown while a retry was recorded, it skipped the retry; thrown while a failure was recorded or logged, it left the message unsettled and ended the consume loop of the endpoint. The outcome of the consumer alone now decides the settlement.
- Core: a consumer handler blocked in a publish that was not given the handler's `CancellationToken` could hold `StopAsync` forever, because only closing the bus ends such a publish and the bus was closed after the handlers. `StopAsync` now waits for running handlers until its token is cancelled (the host cancels it after `HostOptions.ShutdownTimeout`), or for the drain timeout (10 seconds by default) when that token cannot be cancelled. It then closes the bus, which fails the blocked publish with `ChannelClosedException` and takes up to 30 seconds when the broker does not take the accepted messages, and waits up to 5 more seconds for the handlers to end. **Behavior change:** the message of a handler that fails because the bus was closed under it is requeued instead of dead-lettered, and a handler that still runs after these limits no longer holds the stop; its message stays unsettled.
- Core: messages that the transport did not take while the bus was closing stayed in `barewire.publish.pending` until the process ended. They are lost at that point and are no longer counted.
- Core: a bus disposed without `StopAsync`, which a host does when its start fails, kept its consumers running. Handlers that published then failed with `ChannelClosedException`, and their messages were dead-lettered, or lost without a dead-letter exchange. `Dispose` and `DisposeAsync` now cancel the consumers first and give running handlers up to 5 seconds to end, so these messages are requeued before the transport is closed.
- Core: a settlement was accepted only during the first 5 seconds after the endpoint began to stop. A handler that finished its work later, but still within the time `StopAsync` waits for handlers, had its `Ack`, `Nack` or `Reject` refused, so the broker delivered the message again. This affected RabbitMQ, Amazon SQS, Google Cloud Pub/Sub and Azure Service Bus endpoints, and Kafka and in-memory endpoints with per-key ordering. The 5 seconds now limit the settlement call itself, and Azure Service Bus, Kafka and in-memory consumers stay open while the endpoint still works on a message. When the broker does not answer one settlement in time, the later ones are not waited for. **Behavior change:** such a consumer is released only when its handlers have ended or the transport is disposed, no longer after a fixed 5 seconds.
- Core: a callback registered on the handler's `CancellationToken` that threw made `StopAsync` throw and left the bus open, and calling `StopAsync` again did nothing. The exception is now logged and the stop continues.
- In-memory transport: when `StopAsync` was called right after `StartAsync`, the drain could skip a queue whose consumer had not started yet, and its accepted messages were dropped. The drain now waits for the consumers to start first.
- RabbitMQ: when a call was cancelled while it was opening the consume connection, also by the time limit of a start, the connection attempt went on in the background, and disposing the transport then waited up to 11 seconds for it. The attempt is now cancelled together with the call.
- RabbitMQ and in-memory transports: a metric or span listener that threw after a request had been sent failed `GetResponseAsync`, although the responder still handled the request. The client now logs a warning (exception type only) and waits for the response.

## [3.1.0] - 2026-11-05

### Added

- In-memory transport: request/response — `IBus.CreateRequestClientAsync<T>()` now works with `AddBareWireInMemory` (send-style requests only; replies are correlated in process, do not use queue capacity and are not subject to `SendTimeout`; 30-second default timeout, at most 1000 pending requests per client; dispose or reuse the client) (#84). **Behavior change:** queue names starting with `bw.reply.` are now reserved for reply addresses, so a topology that declares such a queue fails validation at startup
- Saga: `AddBareWireSagaInMemory<TSaga>()` in `BareWire.Saga` registers the in-memory saga repository (singleton; state lives only in the current process) for tests, samples and local development. Previously the in-memory repository could not be registered from application code, and the documentation of `AddBareWireSagaStateMachine` pointed to `AddBareWireSaga<TSaga>()`, which exists only in `BareWire.Saga.EntityFramework`; it now lists the in-memory, Entity Framework and Redis registrations (#85)
- Serialization: `IOutboundHeaderContributor` in `BareWire.Abstractions.Serialization` — an optional interface a custom `IMessageSerializer` can implement to add outbound transport headers after the framework has written its own (including the W3C trace context). Contributors may only add their own headers; they must not modify or remove existing ones. The MassTransit envelope serializer uses it to write `MT-Activity-Id` (#86)

### Fixed

- Distributed tracing between BareWire and MassTransit: the trace was lost in both directions. MassTransit reads and writes `MT-Activity-Id` (W3C `traceparent` format) instead of `traceparent`, so a BareWire consumer now falls back to `MT-Activity-Id` when `traceparent` is absent (`traceparent` wins when both are present; an invalid `traceparent` starts a new trace), and messages serialized with the MassTransit envelope now carry `MT-Activity-Id` equal to `traceparent`. This covers `PublishAsync`, `ISendEndpoint.SendAsync`, `SendRawAsync`/`PublishRawAsync`, replies to a MassTransit requester and the RabbitMQ request client. Raw-first is preserved: the default JSON serializer adds no `MT-Activity-Id`. The RabbitMQ header mapper now always maps the trace headers (`traceparent`, `tracestate`, `baggage`, `MT-Activity-Id`) 1:1 in both directions, even with `IgnoreUnmappedHeaders` (previously outbound trace headers were dropped in that configuration); an explicit custom mapping of `tracestate`, `baggage` or `MT-Activity-Id` wins (#86)
- Distributed tracing: `ISendEndpoint.SendAsync`, `SendRawAsync`, `PublishRawAsync` and the RabbitMQ request client did not create a publish span or inject the W3C trace context (only `PublishAsync` did); they now do. The in-memory request client now creates a publish span and injects the trace context as well. The span destination tag carries no credentials or query string, and the request client span does not carry the request correlation id. Known limit: replies through a custom `ISendEndpoint` implementation do not get `MT-Activity-Id`. The one or two extra headers count against transport header limits (Amazon SQS allows 10 message attributes, Google Cloud Pub/Sub limits attributes as well)
- Distributed tracing: the consume span was started only after the consumer had finished, so it was not the parent of the work done inside the consumer — publishes, sends and outgoing calls made by a consumer started a separate span tree. The consume span is now started before dispatch and is `Activity.Current` for the middleware and the consumer; its name (`{MessageType} process`) is unchanged
- Redis saga persistence: `AddBareWireSagaRedis<TSaga>()` registered `RedisSagaRepository<TSaga>` with an internal constructor, so the DI container could not resolve `ISagaRepository<TSaga>` — the host failed at `ValidateOnBuild` (on by default in Development) or on the first saga message. The repository is now resolvable (#85)

## [3.0.0] - 2026-10-23

### Added

- `ConsumerDefinition<TConsumer>`: a per-consumer configuration class discovered through DI at startup — retry (`IRetryConfigurator` is now public in Abstractions), prefetch, concurrency, routing keys and opt-in RabbitMQ consumer topology; the new `Consumer<TConsumer>()` overload infers the message type for consumers implementing a single `IConsumer<T>`, and untyped definitions log a secure-by-default warning. See the `ConsumerDefinitionShowcase` sample
- In-memory transport: new `BareWire.Transport.InMemory` package and `BareWire.InMemory` bundle (`AddBareWireWithInMemory`) with bounded queues and send timeout, topic routing, settlement mirroring RabbitMQ, graceful drain, native saga timeout scheduling, metrics and startup diagnostics; `BareWireTestHarness` now runs on it. See the `InMemoryModularMonolith` sample, which switches between in-memory and RabbitMQ by registration only
- Outbox: rows released after a transport nack are deferred with per-row jitter instead of being retried at once (per-key barrier rows are released immediately); new rows and due retries are claimed as two fair classes; rate-limited retry logging and retry backlog metrics
- Retry-attempt observability on the public retry surface, an inbox duplicates metric with an endpoint-derived tag, and transport queue health in `IBusControl.CheckHealth`
- RabbitMQ: a receive endpoint whose consumer waits for automatic connection recovery for 30 seconds or more is now reported as `Degraded` by the bus health check, with a description of how long it has waited and whether the connection is still down or open without the consumer; a `Warning` is logged once when the limit is reached and an `Information` entry when the consumer recovers after it. This covers a connection that never comes back and a consumer that the client cannot re-register (for example because its queue was deleted). The endpoint is not restarted automatically
- RabbitMQ: the transport adapter now writes an `Information` entry after a topology deployment succeeds, with the number of exchanges, queues, exchange-to-queue bindings and exchange-to-exchange bindings declared (counts only, never element names; written for an empty topology too, with zeros). This is an operational `ILogger` entry, not an audit sink: a failed or cancelled deployment surfaces as an exception to the caller and is not logged by this entry, and the per-element result (created or already existing) is not available. Starting the bus already logs a general topology summary under the `BareWireBusControl` category, so starting a RabbitMQ bus with a configured topology now writes two entries: the bus summary and the adapter entry, which also includes the binding counts. The adapter entry also covers an explicit `IBusControl.DeployTopologyAsync` call and saga delay-requeue scheduling, which deploys its delay queue for every event that schedules a timeout and therefore writes one entry per scheduled timeout. Raising the minimum level of the `RabbitMqTransportAdapter` category hides this entry but also the connection-established and connection-recovered entries; the bus entry has a different category and is not affected

### Fixed

- RabbitMQ (saga delay-requeue scheduling): the delay queue is now marked as declared only after its declaration has succeeded. Previously it was marked before the declaration was sent, so if the declaration failed or was cancelled, a later timeout with the same delay and destination handled by the same schedule provider would have skipped the declaration and been sent to a queue that might not exist. The delay-requeue provider is still created for every event, so each event that schedules a timeout still declares its delay queue
- RabbitMQ: credentials set through the host configurator (`Username` / `Password`) were never applied: the broker connection of the transport and the connection of the request client factory used only the credentials from the connection string (or the client defaults). Both connections now apply the configured credentials over those from the connection string. **Behavior change:** when both the connection string and the host configurator carry credentials, the host configurator now wins, as documented; a misconfigured override now fails authentication on every connection attempt (with no extra backoff, as with wrong credentials in the connection string)
- RabbitMQ: when declaring topology failed (or the caller cancelled it) and closing the temporary topology channel also failed, the close exception replaced the original `TopologyDeploymentException` (or `OperationCanceledException`) and the channel was never disposed; a hung close or dispose could also block `DeployTopologyAsync` for the client's own timeout. The topology channel is now closed only while it is open, with its own 5-second limit that the caller's cancellation does not shorten, and always disposed within 5 seconds; disposing the transport ends a close in progress at once (logged at `Debug`) and skips the close when the transport is already disposed. Any other failure of either step is logged at `Warning` and never replaces the original exception or fails a successful deployment. **Behavior change:** a failure to close or dispose the topology channel no longer replaces the original exception (such as `TopologyDeploymentException` or the caller's `OperationCanceledException`); other declaration errors are not wrapped in `TopologyDeploymentException` by this change
- RabbitMQ: disposing the transport while a caller was connecting or waiting to connect could throw an `ObjectDisposedException` from the internal connection lock instead of the transport's own, leave a waiting caller blocked until its token was cancelled (indefinitely with `CancellationToken.None`), and leak a connection created after the dispose. A caller that waits for or holds the connection lock is now released by the dispose and gets an `ObjectDisposedException` of the transport; a connection created after the dispose is closed by the caller that created it, within the same 5-second limits as the close in `DisposeAsync`, which may finish after `DisposeAsync` has returned. A cancellation requested by the caller still surfaces as `OperationCanceledException`
- RabbitMQ: stopping a receive endpoint or disposing the transport could hang while a consumer channel or the connection was being closed, because the broker never answered the close handshake and the close had no time limit of its own (the endpoint runner released the channel with a token that can never be cancelled, and the client's own limits are 20 to 30 seconds and apply only partly). Closing a consumer channel, closing the connection and disposing either of them are now each limited to 5 seconds (6 seconds for the connection close token, so the client's own 5-second limit ends it first), whatever token the caller passes; a cancelled caller token still ends the close at once. A step that runs out of time is logged at `Warning` and the remaining resources are still released, and a failure while disposing the connection no longer escapes the transport's `DisposeAsync`. Worst-case time of the transport's `DisposeAsync` is now, per open consumer channel, up to 10 seconds, plus up to 11 seconds for the connection
- Kafka and in-memory transports: calling the transport adapter's `ConsumeAsync` directly with a `FullMode` other than `Wait` or a non-positive `MaxInFlightMessages` was accepted. On Kafka, a message rejected by a full internal buffer never reached the handler and held the partition commit at its offset, so the partition stopped committing until a restart or rebalance; a non-positive `MaxInFlightMessages` lowered the per-partition tracking limit and could hold the partition commit the same way. **Behavior change:** both transports now throw `ArgumentOutOfRangeException` when `FullMode` is not `Wait` or `InternalQueueCapacity` or `MaxInFlightMessages` is not positive, before any broker call (as RabbitMQ, Amazon SQS, Google Cloud Pub/Sub and Azure Service Bus already do); receive endpoints configured through the bus are unaffected.
- Receive endpoints without per-key ordering: on shutdown, `Ack`/`Nack`/`Reject` were issued with the already-cancelled endpoint token, so the broker SDK rejected the settlement and the message was redelivered after the lock or visibility timeout with a raised delivery count. They now settle with a token that is cancelled 5 seconds after stop (the same budget ordered lanes use); a settlement still running when the budget ends is logged at `Debug`. After any settlement the loop no longer pulls another message once stop is requested, and a failed settlement logs only the exception type. Worst-case shutdown time grows by up to 5 seconds
- Receive endpoints with per-key ordering: a lane whose worker failed (or whose durable park was cancelled) left the messages queued behind it unsettled, undisposed and holding their flow-control credit, and the reader could block on that full lane until the endpoint stopped. The lane now drains its queue: each message is requeued, its credit released and its buffer returned. While the endpoint is running each requeue waits 100 ms, so a failed lane slows the endpoint to about 10 messages per second instead of redelivering in a tight loop (a `Warning` is logged every 100 drained messages and when the drain ends); after stop the drain runs without delay within the 5-second settlement budget. Requeued messages may be redelivered out of order relative to the failed head message
- RabbitMQ: after the connection dropped and the client recovered it, the consumer could keep handing the runner messages it had buffered before the channel closed (the broker redelivers them, so handlers ran twice), and the endpoint stopped receiving once the buffer was drained. Buffered deliveries of a closed channel are now discarded without being settled, and when the client is going to recover the channel (automatic recovery enabled, connection lost, not closed by the application or refused with 403) the consumer keeps receiving from the recovered channel; otherwise the stream ends as before. A message already being handled when the channel closes may still be processed twice (at-least-once). If recovery never succeeds, or succeeds without re-registering the consumer (for example the queue was deleted), the endpoint keeps waiting for deliveries and is reported by the health check (see Added). Known limit: with a `NetworkRecoveryInterval` close to zero, a fresh delivery of the recovered channel can be dropped without settlement and is redelivered by the broker once the channel closes or the consumer times out.
- RabbitMQ: consumer channels are no longer leaked when consumer setup (`basic.qos` or `basic.consume`) fails, when the transport is disposed while a consumer is starting, or when a consumer stops before receiving any message.
- Azure Service Bus with sessions: when a session went idle, the session consumer released it immediately — it stopped forwarding, removed the session's in-flight entries and closed the session receiver — even though the handler could still be processing messages of that session. Their late `Ack`/`Nack` then failed with `BareWireTransportException`, the message lock expired and the message was redelivered with a raised delivery count; the released session could also be accepted by another consumer while older messages were still in the handler, breaking per-session ordering. An idle session now stops receiving and stays locked until every message it forwarded is settled, at most until its session lock ends (with auto-renewal: up to `MaxAutoLockRenewDuration` plus one lock period); a lost session lock, consumer stop or adapter disposal ends the wait earlier, and a session released with unsettled messages logs a warning. While it waits, the session keeps its `MaxConcurrentSessions` slot, so with the default of 1 a hung handler on an idle session blocks the endpoint until the session lock ends
- Amazon SQS, Google Cloud Pub/Sub and Azure Service Bus: received messages are no longer discarded when the consumer's internal buffer is full. SQS and Pub/Sub lost messages from later receives when both the endpoint `PrefetchCount` and the transport's `MaxInFlightMessages` exceeded 1000 (or, when `ConsumeAsync` was called directly, when `InternalQueueCapacity` was below both limits); they came back only after the visibility timeout or acknowledgement deadline with a raised delivery count. The internal buffer is now sized to hold at least `MaxInFlightMessages`, so its worst-case memory grows with the smaller of the endpoint and transport in-flight limits multiplied by the message body size. Azure Service Bus with sessions (`UseSessions` with two or more concurrent sessions): when several sessions waited for room in the shared buffer, the session that lost the race for a freed slot had its message discarded, and it was redelivered only after the session was released or its lock expired, out of order and with a raised delivery count; sessions now wait for room in turn. **Behavior change:** calling the transport adapter's `ConsumeAsync` directly on these transports with a `FullMode` other than `Wait`, or with a non-positive `MaxInFlightMessages` / `InternalQueueCapacity`, now throws `ArgumentOutOfRangeException` before any broker call (as RabbitMQ does); receive endpoints configured through the bus are unaffected
- Receive endpoints with per-key ordering: on shutdown, lanes settled their messages only after Azure Service Bus (with and without sessions), Kafka and in-memory consumers had already been unregistered and closed, so a late `Ack`/`Nack` was lost and the message was redelivered after the lock or visibility timeout with a raised delivery count; lanes also settled with the already-cancelled endpoint token, so the broker SDK rejected the settlement. Lanes now settle with a token that is cancelled 5 seconds after stop, and those consumers, after they stop receiving and release their buffered messages, wait up to 5 seconds until every message handed to the endpoint is settled (including settlements still in progress, such as a Kafka retry or dead-letter republish) before they unregister and close. Disposing the transport adapter skips this wait. The ordered path no longer pulls another message after stop is requested, and a lane fault is logged once. Worst-case consumer shutdown time grows by up to 5 seconds (about 20 seconds for Azure Service Bus sessions), so keep `HostOptions.ShutdownTimeout` at or above it. Amazon SQS, Google Cloud Pub/Sub, RabbitMQ and endpoints without per-key ordering are unchanged
- Amazon SQS and Google Cloud Pub/Sub: a full shared in-flight registry no longer causes messages to be received and then skipped until the visibility timeout or acknowledgement deadline expired (raising the delivery count towards the dead-letter queue). In-flight slots are now reserved atomically before each receive, a receive never asks the broker for more messages than there are free slots, each endpoint buffers at most `PrefetchCount` messages, each receive is capped at an equal share of the limit across the adapter's active endpoints (so one idle endpoint can no longer hold every slot during a long poll), and receiving pauses while no slot is free. A message that still cannot be registered is returned to the broker immediately in a single batch call (visibility timeout / acknowledgement deadline 0)
- RabbitMQ: settling a message whose `BW-ConsumerChannelId` header was missing or named a channel that had already been released fell back to the only active consumer channel, or to any open channel. A delivery tag is valid only on the channel that issued it, so this could acknowledge another consumer's message or close a healthy channel with `PRECONDITION_FAILED`. Settlement and durable parking now use only the channel named by the header; when it cannot be found, settlement logs a warning and throws `BareWireTransportException`, durable parking reports failure, and the message stays unacknowledged until the broker returns it when its channel closes. Manually constructed messages without that header can no longer be settled through the RabbitMQ transport
- RabbitMQ: a consumer whose prefetch count exceeded the adapter's internal queue capacity nack-requeued deliveries during normal operation, causing needless redeliveries and raising `x-delivery-count` on quorum queues. The internal buffer is now sized to hold at least a full prefetch window, so its worst-case memory now scales with the prefetch count (`PrefetchCount` multiplied by the message body size; `MaxInFlightBytes` does not bound it). Calling the transport adapter's `ConsumeAsync` directly with a `FullMode` other than `Wait`, or with a non-positive `MaxInFlightMessages` / `InternalQueueCapacity`, now throws `ArgumentOutOfRangeException` before a channel is opened; `MaxInFlightMessages = 0` previously produced an unlimited AMQP prefetch and is now rejected
- Consumer-level retry: a retry policy set on a consumer with `consumer.Retry(...)` (inline or in a `ConsumerDefinition<TConsumer>`) was stored but never applied at runtime, so the first exception dead-lettered the message. The policy is now built when the endpoint starts and wraps that consumer's invocation; deserialization failures are not retried by it
- SQLite: the transactional outbox/inbox middleware no longer relies on a `TransactionScope` that Microsoft.Data.Sqlite cannot enlist in. On SQLite each consume now runs in an explicit local transaction (deferred `BEGIN`), so the outbox messages and the inbox processed marker commit or roll back atomically and the `AmbientTransactionWarning` suppression is no longer needed. PostgreSQL and SQL Server keep using a `TransactionScope`
- Documentation: the getting-started guide, the transport articles and the package READMEs no longer show APIs that do not exist (`bus.AddConsumer`, `wire.AddConsumer`, `UseJsonSerializer`, `builder.AddBareWire(wire => ...)`). RabbitMQ examples register consumers via `ReceiveEndpoint(...).Consumer<TConsumer, TMessage>()` and declare a default exchange, the getting-started guide notes `amqps://` for production
- Kafka, Amazon SQS, Azure Service Bus and Google Cloud Pub/Sub: consumers can now be registered declaratively with `ReceiveEndpoint(name, e => e.Consumer<TConsumer, TMessage>())` on the transport configurator. Previously these transports registered no receive endpoints, so the bus never started a consume loop for them. Endpoint entities (topics, queues, subscriptions) are provisioned out of band. `IBus.ConnectReceiveEndpoint` is still not supported
- Amazon SQS and Google Cloud Pub/Sub: the in-flight registry is created once per adapter instead of lazily, so several receive endpoints on one adapter no longer race and leave messages unsettled (redelivered as duplicates). `MaxInFlightMessages` is shared by all endpoints of the adapter; sizing it to at least the sum of their `PrefetchCount` is a performance hint, not a correctness requirement
- Receive endpoints: an exception other than cancellation thrown after a message was read but before it reached its handler (credit wait, ordering-key resolution, lane write) left the message undisposed, unsettled and holding its flow-control credit. The message is now settled, its credit released and its buffer returned. Faults caused by the message itself (headers, ordering key) settle with `Nack` (dead-lettered when a dead-letter exchange is configured, otherwise logged as lost), record a warning and a failure metric (`error_type` `HandoffFault`), and the endpoint keeps consuming; it stops only after 10 such faults on different messages in a row (redeliveries of the same message are not counted), so a misclassified infrastructure failure cannot spin the loop. Infrastructure faults settle with `Requeue` and still stop the consume loop. What `Nack` does depends on the transport: RabbitMQ and in-memory reject the delivery, Azure Service Bus, SQS, Pub/Sub and Kafka redeliver it up to the broker limit, so configure a dead-letter policy on the broker (SQS redrive policy, Pub/Sub dead-letter topic, Service Bus max delivery count) to stop a poison message from being redelivered indefinitely.
- Amazon SQS, Google Cloud Pub/Sub and Azure Service Bus: stopping a consumer no longer leaves its buffered messages invisible until the visibility timeout, ack deadline or lock expiry. After cancellation the consumer hands no further buffered message to the endpoint, stops receiving, removes buffered messages from the in-flight registry, returns their buffers and releases them to the broker in batches (SQS `ChangeMessageVisibilityBatch`, Pub/Sub `ModifyAckDeadline(0)`, Service Bus `Abandon`) within a 5-second shutdown budget per consumer; messages received after cancellation are released the same way. On Service Bus a `Requeue`/`Nack` issued while the consumer stops waits until receiving has stopped, so the message is not redelivered to the stopping consumer, and session receivers stay open until in-flight messages are settled. Each message is redelivered at most once per shutdown. Shutdown and settlement logs no longer include exception messages, receipt handles, ack ids or lock tokens
- Amazon SQS: sending a batch threw `NullReferenceException` with AWSSDK.SQS 4.x, which returns `null` instead of empty response collections; batch sends, the receive loop and dead-letter topology deployment now handle `null` collections
- Amazon SQS: with a custom `ServiceUrl` the region is now used only for request signing (`AuthenticationRegion`) instead of also setting `RegionEndpoint`, which removes about 1.5 s of client-side overhead per call against LocalStack and other custom endpoints

### Changed

- **Behavior change:** the bus health description (`IBusControl.CheckHealth` and the `barewire` health check) mentions capacity only when flow control causes the worst status. When the worst status comes from the transport alone — a RabbitMQ consumer waiting for automatic recovery or an in-memory queue at or above 90% of capacity — the summary is now `One or more endpoints are degraded.` (previously `One or more endpoints are approaching capacity.`) or `One or more endpoints are unhealthy.` (previously `One or more endpoints are at capacity.`), followed by the transport's description as before. Health statuses are unchanged; update alerts or dashboards that match on the description text
- Bumped the transitive MessagePack pin to 2.5.307 to clear the NuGetAudit advisory GHSA-qhrr-8q5h-9q3h (NU1902), which failed `dotnet restore` under warnings-as-errors
- **Behavior change:** registering a second, different transport in one service collection (for example `AddBareWireRabbitMq` followed by `AddBareWireKafka`) now throws `BareWireConfigurationException`. Previously the second transport's adapter and receive endpoints were silently ignored. Register exactly one transport per service collection; support for multiple transports is planned.
- **Behavior change:** calling the same transport registration method (`AddBareWireRabbitMq`, `AddBareWireInMemory`, `AddBareWireKafka`, `AddBareWireSqs`, `AddBareWireAzureServiceBus` or `AddBareWirePubSub`) a second time on one service collection now throws `BareWireConfigurationException` before the second configuration delegate runs. This also applies to the bundle methods `AddBareWireWithRabbitMq`, `AddBareWireWithKafka`, `AddBareWireWithSqs`, `AddBareWireWithAzureServiceBus` and `AddBareWireWithPubSub`: calling one of them twice, or combining it with the transport method it wraps, now throws as well. Previously the second call's receive endpoints, topology and options — including its TLS settings and credentials — were silently ignored, and with RabbitMQ its exchange and routing-key mappings replaced those of the first call. Declare every receive endpoint, topology and mapping in a single call.
- Kafka: declaring a receive endpoint without `ConsumerGroup` now fails at configuration time with `BareWireConfigurationException` instead of in the consume loop
- **Behavior change:** retry settings now have upper bounds. A retry count above 100 or a single retry delay above 1 hour fails `StartAsync` with `BareWireConfigurationException` before the bus is marked started — for consumer policies (`Interval`, `Incremental`, `Exponential`, including the largest computed `Incremental` delay) and for endpoint `RetryCount`/`RetryInterval` (the interval is checked when `RetryCount` is greater than zero; negative values are rejected too). Previously such values were accepted and failed or overflowed only during delivery. Retry delays are computed without overflow and clamped before waiting, and the retry log reports the delay that is actually awaited
- **Behavior change:** consumers configured with `consumer.Retry(...)` are now actually retried. The consumer policy replaces the endpoint `RetryCount`/`RetryInterval` for that consumer (attempts are not multiplied); consumers without their own policy, raw consumers and sagas keep the endpoint retry. An empty retry configuration now fails `StartAsync` with `BareWireConfigurationException` before the bus is marked started. Item keys prefixed with `retry:` and `inbox:` in `MessageContext.Items` are reserved for the framework
- **Breaking for SQLite users:** a consumer `DbContext` that shares `IOutboxConnectionAccessor.Current` must call `Database.UseTransaction(accessor.CurrentTransaction)`. `IOutboxConnectionAccessor.CurrentTransaction` is new (default `null` on providers that use a `TransactionScope`). The transaction is owned by the middleware: consumers must not commit, roll back or dispose it, otherwise the middleware throws `InvalidOperationException`
- SQLite limitations documented: WAL read-then-write transactions can fail with `SQLITE_BUSY_SNAPSHOT` (start with a write), shared-cache SQLite is not supported for consume transactions, and suppressing `AmbientTransactionWarning` on a non-SQLite provider silently disables atomicity and is unsupported

## [2.0.4] - 2026-06-29

### Changed

- `IRequestClient<T>` now extends `IAsyncDisposable`, so request clients returned by `IBus.CreateRequestClientAsync` can be released with `await using`. Source-compatible for callers; breaking only for external implementations of `IRequestClient<T>`, which must now provide `DisposeAsync` (#41)

### Fixed

- Surfaced disposability on the `IRequestClient<T>` contract so callers get a compile-time signal to dispose request clients. The disposable implementation was previously `internal`-only, so undisposed clients left their exclusive auto-delete response queue (plus channel and consumer) on the broker until the shared connection closed on restart, causing temporary queues to accumulate (#41)

## [2.0.3] - 2026-06-28

### Added

- Single-commit connection sharing in the outbox — consumers reuse the outbox's pinned connection so processed-record writes commit atomically without two-phase commit (2PC)

### Fixed

- Provider-aware outbox `PerKey` guard, with drain-loop pacing and startup gating

### Changed

- `TransactionalOutbox` and `InboxDeduplication` samples now share the outbox connection and drop 2PC

### Documentation

- Documented the single-commit vs 2PC consumer pattern for the outbox

## [2.0.2] - 2026-06-28

### Fixed

- Persist the inbox `ProcessedAt` marker inside the business transaction, closing a crash window between commit and the separate marker write that allowed duplicate handler execution despite the exactly-once-processing guarantee (#36)
- Fail fast at startup when the EF Core outbox runs on a provider with no matching atomic SQL dialect, instead of silently degrading to a non-atomic claim/relock; added the `AllowNonAtomicProvider` opt-out for single-instance/testing (#37)

## [2.0.1] - 2026-06-28

### Added

- Opt-in guaranteed-routing for unroutable RabbitMQ publishes

### Fixed

- Atomic outbox inbox re-lock and a resilient publisher loop that survives failures

### Documentation

- Documented all transports and serializers, added a dedicated RabbitMQ transport page, and rewrote the saga guide
- Added per-type MassTransit producer routing to the MassTransit interop guide
- Dropped internal ADR references from public XML doc comments and fixed a deprecated example and the README
- Fixed article inaccuracies

## [2.0.0] - 2026-06-27

### Added

- Single-call transport bundle packages (`AddBareWireWithRabbitMq`/`Kafka`/`AzureServiceBus`/`AwsSqs`/`GooglePubSub`) for one-line registration
- Ergonomic per-type send mapping: generic `DeclareExchange<T>` and grouped `Publish<T>` block (`IPublishConfigurator<T>`)
- Publish-style request/response (`PublishRequest<T>`) with per-type fanout routing, fail-fast exchange-mapping validation, and first-in-wins reply handling
- Consume-time routing-key dispatch: multi-consumer routing, topic wildcards, most-specific-wins matching, and type-less raw-first interop via `AcceptUntyped()` (secure-by-default)
- Per-consumer MassTransit envelope opt-in (`UseMassTransitEnvelope()`) with per-consumer deserializer selection and reply-envelope emission from `RespondAsync`
- Per-key message ordering: `OrderedBy`/`OrderedByHeader` API, `ExchangeType.ConsistentHash`, RabbitMQ single-active-consumer affinity, bounded per-lane depth, and per-key poison handling (park/DLQ)
- Optional per-key head-of-line ordering for the EF Core outbox (`OrderingMode.PerKey`, default OFF)
- Zero-allocation `TopicPatternMatcher` with an internal `ITopicMatcher` seam
- Showcase samples (`ConsumerRoutingKeys`, `OrderedConsumers`, `CompetingResponders`, mixed-consumer MassTransit demo), each with E2E smoke tests

### Changed

- Transport registration: `Use{Transport}` methods are now `[Obsolete]` no-ops, superseded by the `AddBareWireWith{Transport}` bundles
- Outbox retry releases nacked rows immediately for low-latency retry
- Improved startup diagnostics: advisories for envelope opt-in with `AcceptUntyped`, type-less trust-boundary without schema validation, and divergent double-write detection
- Improved ordering-key secrecy: keys are kept out of exception text, logs, and metrics (hashed token)

### Deprecated

- `AddPartitionerMiddleware` is deprecated in favor of `OrderedByHeader`

### Fixed

- Duplicate delivery under horizontal scaling — `EfCoreOutboxStore` now claims rows per-instance (#24)

### Documentation

- Documented per-consumer MassTransit envelope, consume-time routing keys, ergonomic per-type send mapping, publish-style request/response, single-call registration, per-key ordering, and the README-per-package requirement

## [1.5.1] - 2026-06-23

### Fixed

- Added the missing `BareWire.Saga.Redis` package `README.md` that caused `dotnet pack` to fail with `NU5019` during the v1.5.0 release
- Added a ContractTests guard asserting every packable `src/` package ships a `README.md`, so a missing readme fails in CI before tagging

## [1.5.0] - 2026-06-23

### Added

- Redis SAGA persistence (`BareWire.Saga`): `RedisSagaRepository<T>` with Lua-script optimistic concurrency
- Redis connection configuration with TLS, mutual-TLS (client PFX), Sentinel, and Cluster support
- Roslyn analyzer that enforces `CancellationToken` propagation through async call chains
- Cross-transport header-mapping benchmark suite
- `BareWire.Samples.MassTransitRequestResponse` sample demonstrating BareWire → MassTransit request/response interop
- MassTransit v8.5.10 API and wire-format reference documentation

### Fixed

- BareWire → MassTransit request/response interop: MassTransit requesters now receive replies — completed the request/response envelope mapping and `RespondAsync` reply delivery (#18, #19, #22)
- Pinned `SQLitePCLRaw` to the patched 3.x line to resolve security advisory GHSA-2m69-gcr7-jv3q

### Changed

- Translated remaining Polish code comments and analyzer messages to English

## [1.4.0] - 2026-06-18

### Added

- Azure Service Bus transport (`BareWire.Transport.AzureServiceBus`): `AzureServiceBusTransportAdapter` with native sessions (per-session FIFO, lock auto-renewal), scheduled messages (schedule + cancel), and Entra ID + SAS authentication — tasks R2.1–R2.5
- MessagePack serialization (`BareWire.Serialization.MsgPack`): `MessagePackSerializer` with zero-copy pipeline and Content-Type deserializer routing — tasks R3.1–R3.3
- AWS SQS transport (`BareWire.Transport.AWS.SQS`): `SqsTransportAdapter` with batch producer and long-polling consumer, FIFO queues (MessageGroupId + deduplication), IAM instance-profile auth, SSE encryption at rest, and RedrivePolicy DLQ — tasks R4.1–R4.4
- Google Pub/Sub transport (`BareWire.Transport.Google.PubSub`): Pub/Sub transport adapter with ordering keys and dead-letter topics — tasks R5.1–R5.4

### Fixed

- RabbitMQ request clients now honour per-type serializer/exchange configuration (#13)

## [1.3.1] - 2026-06-16

### Fixed

- Added the missing `BareWire.Transport.Kafka` package `README.md` that caused `dotnet pack` to fail with `NU5019` during the v1.3.0 release

## [1.3.0] - 2026-06-16

### Added

- Kafka transport (`BareWire.Transport.Kafka`): `KafkaTransportAdapter` with idempotent producer, consumer-group consume with partition assignment, retry-topic and DLQ-topic pattern, and `KafkaTopologyConfigurator` — tasks R1.1–R1.4
- CloudEvents support (`BareWire.CloudEvents`): dual-mode (binary + structured) CloudEvents 1.0.2 envelope (de)serialization with zero per-message allocation in binary mode, fail-fast mandatory-attribute validation, Content-Type routing, and DI activation helpers (`AddCloudEvents` / `AddCloudEventsEnvelope`) — tasks 13.1–13.16
- `BareWire.Samples.CloudEventsInterop` sample demonstrating binary, structured, and raw read-side interop

### Fixed

- RabbitMQ integration tests now publish via an explicit `BW-Exchange=""` header — task B1
- Hardened structured CloudEvents envelope deserialization against untrusted input (SEC-1)

### Changed

- Bumped OpenTelemetry to 1.16.0
- CI skips GitHub Release creation when a release already exists, and cleared pre-existing NuGetAudit advisories (NU1902 OpenTelemetry, NU1903 MessagePack)

## [1.2.7] - 2026-04-10

### Added

- `IQueueConfigurator` fluent API for queue arguments (e.g., TTL, max-length, dead-letter exchange) — task 3.14

### Fixed

- Race condition in E2E019/E2E020 tests and flaky timeout in E2E004

### Changed

- Mobile-responsive styles for hero, features, concepts, and stats sections on docs landing page

## [1.2.6] - 2026-04-09

### Added

- `MapExchange<T>` for type-to-exchange routing — task 3.13

## [1.2.5] - 2026-04-08

### Changed

- Package project URLs point to docs site (barewire.wizardsoftware.pl)
- GitHub Packages push owner fixed to Wizard-Software

### Added

- Hero landing page, Wizard-Software branding, and sidebar nav for DocFX site
- DocFX site bootstrap with GitHub Pages deployment

## [1.2.4] - 2026-04-07

### Added

- Publish-side serializer override for MassTransit publish-only bridge

### Fixed

- Hash non-Guid CorrelationId in PartitionerMiddleware for consistent partitioning

### Changed

- Automatic GitHub Release with release notes on tag push (CI)
- MIT license added

## [1.2.3] - 2026-04-06

### Added

- MassTransit envelope serializer with per-endpoint activation
- User documentation for inbox, custom serializers, and MassTransit interop
- MassTransit interop package with envelope deserialization and E2E tests
- NuGet package metadata, per-package README, and icon

### Fixed

- Stabilized E2E-008 RetryAndDlq flaky test (task 10.21)
- Release workflow runs only unit and contract tests

### Changed

- Enhanced unit tests for service collection extensions and pipeline components

[Unreleased]: https://github.com/Wizard-Software/BareWire/compare/v3.2.0...HEAD
[3.2.0]: https://github.com/Wizard-Software/BareWire/compare/v3.1.0...v3.2.0
[3.1.0]: https://github.com/Wizard-Software/BareWire/compare/v3.0.0...v3.1.0
[3.0.0]: https://github.com/Wizard-Software/BareWire/compare/v2.0.4...v3.0.0
[2.0.4]: https://github.com/Wizard-Software/BareWire/compare/v2.0.3...v2.0.4
[2.0.3]: https://github.com/Wizard-Software/BareWire/compare/v2.0.2...v2.0.3
[2.0.2]: https://github.com/Wizard-Software/BareWire/compare/v2.0.1...v2.0.2
[2.0.1]: https://github.com/Wizard-Software/BareWire/compare/v2.0.0...v2.0.1
[2.0.0]: https://github.com/Wizard-Software/BareWire/compare/v1.5.1...v2.0.0
[1.5.1]: https://github.com/Wizard-Software/BareWire/compare/v1.5.0...v1.5.1
[1.5.0]: https://github.com/Wizard-Software/BareWire/compare/v1.4.0...v1.5.0
[1.4.0]: https://github.com/Wizard-Software/BareWire/compare/v1.3.1...v1.4.0
[1.3.1]: https://github.com/Wizard-Software/BareWire/compare/v1.3.0...v1.3.1
[1.3.0]: https://github.com/Wizard-Software/BareWire/compare/v1.2.7...v1.3.0
[1.2.7]: https://github.com/Wizard-Software/BareWire/compare/v1.2.6...v1.2.7
[1.2.6]: https://github.com/Wizard-Software/BareWire/compare/v1.2.5...v1.2.6
[1.2.5]: https://github.com/Wizard-Software/BareWire/compare/v1.2.4...v1.2.5
[1.2.4]: https://github.com/Wizard-Software/BareWire/compare/v1.2.3...v1.2.4
[1.2.3]: https://github.com/Wizard-Software/BareWire/releases/tag/v1.2.3
