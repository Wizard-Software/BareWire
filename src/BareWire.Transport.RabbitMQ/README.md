# BareWire.Transport.RabbitMQ

RabbitMQ transport provider for BareWire with manual topology control and separate consume and publish connections.

## Installation

```bash
dotnet add package BareWire.Transport.RabbitMQ
```

## Usage

```csharp
builder.Services.AddBareWireJsonSerializer();
builder.Services.AddBareWireRabbitMq(rmq =>
{
    rmq.Host("amqp://guest:guest@localhost:5672/");
    rmq.ConfigureTopology(t =>
    {
        t.DeclareExchange("orders", ExchangeType.Topic);
        t.DeclareQueue("order-processing");
        t.BindExchangeToQueue("orders", "order-processing", "order.created");
    });
});
builder.Services.AddBareWire(bus => { /* middleware, serializer mappings... */ });
```

## Features

- Manual topology by default (`ConfigureConsumeTopology = false`)
- Separate consume and publish connections per bus, so a publish block from the broker never stalls consumption
- TLS/mTLS support
- Auto-topology available as opt-in
- Opt-in guaranteed routing (`GuaranteedRouting()`) — publishes `mandatory` and maps an unroutable message to `SendResult.IsConfirmed:false` (acted on by the outbox dispatcher for at-least-once; the direct fire-and-forget path logs the loss but does not redeliver); default off, bit-identical to before
- A broker nack on the direct publish path is retried: the batch stops and resumes from the nacked message, so the publish order is kept, with at most 3 attempts per batch; then the loss is logged and counted in `barewire.publish.rejected`
- Reserved `BW-*` header trust boundary — an unmapped `BW-*` header is never sent on the wire and is dropped on receive (case-insensitive), except the two delayed redelivery counters `BW-DelayedRedeliveryCount` and `BW-DelayedRedeliveryDeferrals` (exact letter case, at most 10 characters; consumer code must not trust them). Routing metadata (`BW-Exchange`, `BW-RoutingKey`, `BW-ConsumerChannelId`, `BW-Redelivered`) is always stamped by the transport from the delivery itself; `MapHeader`, `MapCorrelationId` and `MapMessageType` reject the two counter names and `BW-Redelivered`, the broker-interpreted AMQP headers `x-opt-delivery-time`, `CC` and `BCC`, and the broker-written headers `x-death`, `x-first-death-*`, `x-last-death-*`, `x-delivery-count` and `x-received-from`, in any letter case; the message type, `message-id`, `correlation-id`, `reply-to`, `content-type` and `traceparent` remain under the publisher's control — restrict untrusted publishers with broker permissions or an authorization middleware rather than relying on the header filter alone. Carry your own `BW-*` header through the broker with an explicit mapping, e.g. `headers.MapHeader("BW-TenantId", "BW-TenantId")`. **Behavior change:** an unmapped raw `BW-*` header a publisher sets no longer reaches consumers (except the two delayed redelivery counters) — map it explicitly to keep receiving it; for the message type, set the AMQP `type` property or configure `MapMessageType(...)` (a raw `BW-MessageType` header keeps working only while `type` is empty)

## Connections

The adapter opens two AMQP connections per bus, both built from the same connection string, credentials, TLS settings and recovery settings:

- `BareWire-consume` carries consumption, topology deployment and ACK/NACK settlement.
- `BareWire-publish` carries every publication, including the confirmed re-publication of the durable park.

When the broker blocks publishing (for example on a memory or disk alarm) it blocks the whole connection that publishes; keeping publication on its own connection means deliveries and acknowledgements on the consume connection keep flowing.

Connection count per bus:

- 2 connections from the moment the bus starts (both are opened in `StartAsync`), also for a service that only publishes or only consumes, and for a bus without receive endpoints that never publishes.
- +1 in steady state when the request client is used: it opens its own connection, `BareWire-request`, built from the same connection string, credentials, TLS settings and recovery settings as the adapter's connections. After a broker outage, the replaced request connection may stay open until the process ends (at most one extra connection per outage), and it counts towards the broker connection limit.
- +1 briefly while the publish connection is reopened (the replaced connection is closed in the background while the new one is already open).

Set the broker connection limit to at least 4 per bus when the request client is used, otherwise to at least 3 — after broker outages the request client may hold one extra connection per outage, so leave headroom above that.

### Bus start

The bus opens both connections (`BareWire-consume`, then `BareWire-publish`) in `StartAsync`, so `StartAsync` performs two connection handshakes.

- When at least one receive endpoint with consumers uses delayed redelivery, a failure to open either connection fails `StartAsync` with `BareWireTransportException` (the original error is its `InnerException`). The connection opened by that attempt is closed and the bus stays stopped, so `StartAsync` can be called again. Each of the two opens is bounded by the RabbitMQ client's connection timeout plus its handshake timeout, and closing a connection from the failed attempt can add up to about 11 seconds, so pass a cancellation token to `StartAsync` as the hard bound.
- Otherwise both opens together are bounded by `DelayedRedeliveryConfirmTimeout`. A failure or timeout is logged as a warning (exception type names only), the bus starts anyway, and a connection that is not open yet opens on first use.
- Cancelling `StartAsync` always surfaces as `OperationCanceledException`.
- `ConnectionTimeout` does not bound these opens.

Notes:

- Opening the publish connection from the durable park, and every reopen of it, is bounded by `DelayedRedeliveryConfirmTimeout`. The first open of the publish connection now normally happens while the bus starts, with the limits described under Bus start; only when that attempt failed on a bus without delayed redelivery is the first open triggered by a send still not bounded. When establishing a connection (TCP, TLS and authentication) takes longer than `DelayedRedeliveryConfirmTimeout`, the bounded opens never succeed, so keep the limit well above the typical connection setup time.
- The `ConfigureTls` callback runs on every open of each connection, so it must be idempotent.
- When the client certificate is loaded up front (`WithMutualAuthentication()` with a certificate, or `SslOptions` with `Certs`), the client's automatic recovery keeps using the certificate from the original open; a rotated certificate takes effect on the next open performed by the adapter. This does not apply to a bare `CertPath`, which the RabbitMQ client reads when it establishes TLS.
- A publish connection that is replaced or abandoned during a reopen is closed in the background; it can finish closing after `DisposeAsync` returns, within the connection close bound.

## Delayed redelivery topology

`DeclareDelayedRedelivery` declares the level queues that delayed redelivery uses to hold a message for an interval before it returns to its endpoint queue. Nothing is declared unless you call it, and it does not declare the endpoint queue itself.

```csharp
using BareWire.Transport.RabbitMQ.Topology;

builder.Services.AddBareWireRabbitMq(rmq =>
{
    rmq.Host("amqp://guest:guest@localhost:5672/");
    rmq.ConfigureTopology(t =>
    {
        t.DeclareQueue("orders");
        t.DeclareDelayedRedelivery("orders", d => d
            .Intervals(TimeSpan.FromMinutes(10), TimeSpan.FromHours(1))
            .MaxLength(1_000_000));
    });
});
```

Each interval gets one level queue named `{queue}.delayed-redelivery.{interval}`. The interval is written in the largest whole unit that divides it exactly: `10m`, `90s`, `90m`, `1h`, `1d`. Changing this format later would change the queue names, so it is fixed.

Every level queue is a durable quorum queue with a message TTL equal to its interval. Expired messages are dead-lettered through the default exchange back to the endpoint queue, with the `at-least-once` dead-letter strategy and `reject-publish` overflow. `MaxLength` and `MaxLengthBytes` optionally set `x-max-length` and `x-max-length-bytes` on every level queue. Level queues must not have consumers.

### Native delivery-time strategy (experimental)

`DeclareDelayedRedelivery(queue, d => d.Strategy(RabbitMqDelayedRedeliveryStrategy.NativeDeliveryTime).Intervals(...))` declares no level queues. The transport republishes the copy to the endpoint queue itself with the `x-opt-delivery-time` header (Unix time in milliseconds), and the broker holds it until that time. Requirements:

- RabbitMQ 4.4 or later, and a quorum endpoint queue declared with the BareWire topology (`DeclareQueue(queue, durable: true, autoDelete: false, q => q.SetQueueType(QueueType.Quorum))`).
- The strategy is marked `[Experimental("BWEXP0043")]`: using it without `#pragma warning disable BWEXP0043` or `<NoWarn>BWEXP0043</NoWarn>` is a compile error. The attribute stays until the strategy is covered by a test in CI.
- Intervals are whole seconds: `DeclareDelayedRedelivery` enforces it, and the bus start checks that the intervals of `UseDelayedRedelivery` equal the declared ones.
- `MaxLength` and `MaxLengthBytes` are rejected with this strategy, because there are no level queues to limit.

Measured limit: on RabbitMQ 4.4.1 the broker confirmed, and did not deliver early within the observation window, delays up to 4 294 907 295 ms (60 seconds below the adapter's maximum delay; the last 60 seconds below that maximum were not measured). The broker does not document a maximum. The measurement covers single messages, not a large backlog of delayed copies, and does not prove that a copy is held for the full delay.

Operational notes for the native strategy:

- Clock synchronisation: `x-opt-delivery-time` is an absolute time taken from the application clock and compared with the broker clock. Keep the clocks of application hosts and broker nodes synchronised (NTP); a clock difference shifts the redelivery by the same amount.
- Overflow: delayed copies count towards `x-max-length` / `x-max-length-bytes` of the endpoint queue, so use `x-overflow = reject-publish` on it (also in broker policies). The bus start rejects only endpoint queues declared by the BareWire topology, based on their arguments: a length limit without `x-overflow` (the broker default `drop-head` would silently drop the oldest messages, delayed copies included) or an explicit `drop-head`. Limits and overflow set by broker policies, and queues not declared by BareWire, are not checked.
- A broker that ignores the header: if the broker does not honour `x-opt-delivery-time`, copies return at once, exhaust the levels early and end up in the dead-letter queue. The startup check never detects this. It checks only the broker version, read once at start from the node of the consume connection (a publish can reach another node, for example behind a load balancer or after a rolling upgrade or downgrade), and the queue type of queues declared by BareWire. Keep one version, 4.4 or later, across the cluster.

Validation runs when you call `DeclareDelayedRedelivery`, before anything is declared, and throws `BareWireConfigurationException`:

- 1 to 20 intervals, each a positive number of whole seconds and at most 2^32 - 1 ms (the broker `x-message-ttl` limit, which the adapter applies to both strategies).
- With the TTL plus dead-letter cascade, intervals that format to distinct level queue names, and a level queue name of at most 255 bytes of UTF-8. `NativeDeliveryTime` declares no level queues, so it accepts repeated intervals. Names are validated strictly, so invalid Unicode such as a lone surrogate is rejected.
- An endpoint queue name that does not contain `.delayed-redelivery.`.
- A level queue name that is not already declared with `DeclareQueue`.

Operational notes:

- Without `MaxLength` or `MaxLengthBytes` the level queues have no broker-side limit, so `reject-publish` never takes effect. The limits also bound the dead-letter backlog that builds up while the endpoint queue does not accept messages (at-least-once dead-lettering). Alert on the depth of level queues.
- Every endpoint multiplied by every interval is one replicated quorum queue, which is the cost on the broker.
- Changing an interval after deployment creates a new queue and orphans the old one. Drain the old queue before deleting it, otherwise the messages still waiting in it are lost.
- Changing `MaxLength` or `MaxLengthBytes` on an existing level queue fails on the next declaration with `PRECONDITION_FAILED` (406).

Permissions: the bus declares topology at startup with the application user's credentials. Declaring a level queue for the first time (it carries a dead-letter exchange) needs `configure` and `read` on that queue and `write` on `amq.default`; re-declaring an existing queue needs only `configure`. Each new level queue (an interval change, a new endpoint, a recreated queue) needs `read` again at its own first declaration. If `read` has been narrowed, the next start fails with a 403 and no message is lost, so lift the narrowing for that deployment. `write` on `amq.default` allows publishing to any queue in the vhost. Since level queues are never consumed, `read` can be withheld from them with a regular expression such as `^(?!.*\.delayed-redelivery\.).*$`, but only for a user that does not create them, or after the first deployment (when another user deployed the topology or the queues already exist).

### Startup topology validation

The level queue names belong to the transport. When the RabbitMQ configuration is built (`AddBareWireRabbitMq`), `BareWireConfigurationException` is thrown when a receive endpoint name is a level queue name or contains `.delayed-redelivery.`, or when the topology declares a level queue twice or differently from `DeclareDelayedRedelivery` (other flags or arguments; the message never contains argument values), binds an exchange to a level queue, or dead-letters another queue into a level queue through the default exchange. These rules catch configuration mistakes; they do not protect against forged messages, because the default exchange still reaches every queue.

When at least one receive endpoint with consumers uses delayed redelivery, `StartAsync` validates the delayed redelivery topology before the topology is deployed: the configuration checks run before any connection opens, the broker checks once both connections are open. The topology rules above run again on the topology the bus deploys, so a topology registered outside the configurator is checked too. `StartAsync` then fails with `BareWireConfigurationException` (the option name is in brackets) and the bus stays stopped when:

- a starting endpoint has no `DeclareDelayedRedelivery` for its queue (`{endpoint}.DelayedRedelivery`);
- the intervals of `UseDelayedRedelivery` differ from the declared ones (`{endpoint}.DelayedRedelivery.Intervals.Declaration`);
- the declared endpoint queue has `x-overflow: drop-head`, or has `x-max-length` / `x-max-length-bytes` without `x-overflow` (the broker then defaults to `drop-head`) (`{endpoint}.x-overflow`), because a full queue would silently drop the oldest redelivered copy; set `x-overflow` to `reject-publish` or `reject-publish-dlx` on a length-limited endpoint queue;
- a level queue that the bus does not deploy itself does not exist on the broker (`DeclareDelayedRedelivery.LevelQueues`, the value lists the missing queues);
- with `NativeDeliveryTime`, the declared endpoint queue is not a quorum queue (`{endpoint}.x-queue-type`);
- with `NativeDeliveryTime`, the broker version in the connection `ServerProperties` is lower than 4.4 (`RabbitMQ.ServerProperties.version`).

With the standard registration the bus deploys the level queues itself, so nothing is checked on the broker. Only level queues missing from the topology the bus deploys (for example queues created by CI/CD or by an operator) are checked with a passive `queue.declare` on the consume connection, one throw-away channel per queue, one queue at a time. Each check is bounded by `DelayedRedeliveryConfirmTimeout`, so the checks add at most (starting endpoints with such level queues) x (up to 20 levels) x `DelayedRedeliveryConfirmTimeout` to the start. A broker failure during the checks fails `StartAsync` with `BareWireTransportException` (constant message, the original error is its `InnerException`, only exception type names are logged), and the connections opened by the attempt are closed, which can add up to about 11 seconds.

Permissions for the check: on RabbitMQ 4.3.1 and later a passive declare needs at least one of `configure`, `write` or `read` on the level queue. Without it the broker refuses the check (403) and the start fails with that `BareWireTransportException`, so if you withhold `read` from level queues as described above, keep `configure` or `write` on them for the application user.

Startup warnings (logged; the bus still starts): the declared endpoint queue is a classic queue; the declared quorum endpoint queue has no `x-dead-letter-exchange`; `DeclareDelayedRedelivery` sets neither `MaxLength` nor `MaxLengthBytes`.

Not checked: broker policies, the arguments of queues declared outside BareWire and feature flags cannot be read over AMQP 0-9-1, and topology deployed with `IBusControl.DeployTopologyAsync` after the bus has started does not go through the startup checks. Keeping these consistent is the operator's responsibility.

## Delayed redelivery

Delayed redelivery (second-level retry) holds a message that failed its in-process retries for a longer interval before it returns to the endpoint queue. Enable it with `UseDelayedRedelivery` on a receive endpoint, or on a single consumer inside `Consumer<TConsumer, TMessage>(c => ...)`; both accept the same configuration delegate (`Intervals`, `Handle`, `Ignore`, `FullRetryEachCycle`) and the consumer form overrides the endpoint one. The level queues it publishes to must be declared with `DeclareDelayedRedelivery` (see above).

```csharp
rmq.ReceiveEndpoint("orders", e =>
{
    e.UseDelayedRedelivery(d => d.Intervals(TimeSpan.FromMinutes(10), TimeSpan.FromHours(1)));
    e.Consumer<OrderConsumer, OrderCreated>();
});
```

How the transport redelivers a message:

- With the TTL plus dead-letter cascade strategy (default) it publishes a copy of the message to the level queue for the current interval: the level queue expires the copy and dead-letters it back to the endpoint queue. With the experimental `NativeDeliveryTime` strategy it publishes the copy to the endpoint queue with `x-opt-delivery-time` set to now plus the delay (see Native delivery-time strategy above). Both use the default exchange and a publisher confirm on a dedicated confirm channel per endpoint (on the publish connection).
- The copy carries the counters `BW-DelayedRedeliveryCount` and `BW-DelayedRedeliveryDeferrals`. Broker-managed headers (`x-death`, `x-first-death-*`, `x-last-death-*`, `x-delivery-count`, `x-opt-delivery-time`, `x-received-from`, `CC` and `BCC`) are stripped from the copy; with `NativeDeliveryTime` the transport then writes its own `x-opt-delivery-time`, which also overrides any header mapping.
- The wait for the confirm is bounded by `DelayedRedeliveryConfirmTimeout` (5 seconds by default). The same bound also covers acquiring the confirm channel.
- Outcome of the attempt: a confirm acknowledges the original delivery; a broker nack or a returned message (`basic.return`, for example when no level queue matches the delay with the TTL plus dead-letter cascade) dead-letters the original; a timeout or a closed channel requeues the original after the backoff, so the message is never lost.
- After 3 consecutive confirm timeouts the confirm channel of that endpoint is closed and recreated.
- A message is dead-lettered without being published when, with the TTL plus dead-letter cascade only, the delay is not a whole number of seconds or the level queue name is longer than 255 bytes of UTF-8, or (both strategies) an AMQP short string property of the copy is longer than 255 UTF-8 bytes.
- A message is also dead-lettered without being published when the headers of the copy would not fit one AMQP frame (`frame_max`, 128 KiB by default, or the value the publish connection negotiated). A header that fitted the original can grow in the copy, for example when invalid UTF-8 bytes in a value become the three-byte replacement character.
- There is no limiter for outstanding confirms; the number of unconfirmed publishes on a channel is bounded by the endpoint `ConcurrentMessageLimit`.
- The longest supported delay is 4 294 967 295 ms (about 49.7 days), the broker `x-message-ttl` limit of the TTL plus dead-letter cascade; the adapter applies the same maximum to `NativeDeliveryTime`, for which the measured limit is given above.
- Inbox deduplication across redelivery cycles needs a producer-assigned `MessageId`; a message without one is a new message on each cycle from the Inbox point of view.

## Documentation

Full documentation: [barewire.wizardsoftware.pl](https://barewire.wizardsoftware.pl)

## License

MIT
