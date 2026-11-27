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
- Opt-in guaranteed routing (`GuaranteedRouting()`) — publishes `mandatory` and maps an unroutable message to `SendResult.IsConfirmed:false` (acted on by the outbox dispatcher for at-least-once; the direct fire-and-forget path logs a warning but does not redeliver); default off, bit-identical to before
- Reserved `BW-*` header trust boundary — an unmapped `BW-*` header is never sent on the wire and is dropped on receive (case-insensitive), except the two delayed redelivery counters `BW-DelayedRedeliveryCount` and `BW-DelayedRedeliveryDeferrals` (exact letter case, at most 10 characters; consumer code must not trust them). Routing metadata (`BW-Exchange`, `BW-RoutingKey`, `BW-ConsumerChannelId`, `BW-Redelivered`) is always stamped by the transport from the delivery itself; `MapHeader`, `MapCorrelationId` and `MapMessageType` reject the two counter names and `BW-Redelivered` in any letter case; the message type, `message-id`, `correlation-id`, `reply-to`, `content-type` and `traceparent` remain under the publisher's control — restrict untrusted publishers with broker permissions or an authorization middleware rather than relying on the header filter alone. Carry your own `BW-*` header through the broker with an explicit mapping, e.g. `headers.MapHeader("BW-TenantId", "BW-TenantId")`. **Behavior change:** an unmapped raw `BW-*` header a publisher sets no longer reaches consumers (except the two delayed redelivery counters) — map it explicitly to keep receiving it; for the message type, set the AMQP `type` property or configure `MapMessageType(...)` (a raw `BW-MessageType` header keeps working only while `type` is empty)

## Connections

The adapter opens two AMQP connections per bus, both built from the same connection string, credentials, TLS settings and recovery settings:

- `BareWire-consume` carries consumption, topology deployment and ACK/NACK settlement.
- `BareWire-publish` carries every publication, including the confirmed re-publication of the durable park.

When the broker blocks publishing (for example on a memory or disk alarm) it blocks the whole connection that publishes; keeping publication on its own connection means deliveries and acknowledgements on the consume connection keep flowing.

Connection count per bus:

- 2 connections in steady state.
- +1 in steady state when the request client is used: it opens its own connection, `BareWire-request`, built from the same connection string, credentials, TLS settings and recovery settings as the adapter's connections. After a broker outage, the replaced request connection may stay open until the process ends (at most one extra connection per outage), and it counts towards the broker connection limit.
- +1 briefly while the publish connection is reopened (the replaced connection is closed in the background while the new one is already open).

Set the broker connection limit to at least 4 per bus when the request client is used, otherwise to at least 3 — after broker outages the request client may hold one extra connection per outage, so leave headroom above that.

Notes:

- Opening the publish connection from the durable park, and every reopen of it, is bounded by `DelayedRedeliveryConfirmTimeout`; the very first open triggered by a send is not bounded. When establishing a connection (TCP, TLS and authentication) takes longer than `DelayedRedeliveryConfirmTimeout`, the bounded opens never succeed, so keep the limit well above the typical connection setup time.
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

Validation runs when you call `DeclareDelayedRedelivery`, before anything is declared, and throws `BareWireConfigurationException`:

- 1 to 20 distinct intervals, each a positive number of whole seconds and at most 2^32 - 1 ms (the broker `x-message-ttl` limit).
- A level queue name of at most 255 bytes of UTF-8. Names are validated strictly, so invalid Unicode such as a lone surrogate is rejected.
- An endpoint queue name that does not contain `.delayed-redelivery.`.
- A level queue name that is not already declared with `DeclareQueue`.

Operational notes:

- Without `MaxLength` or `MaxLengthBytes` the level queues have no broker-side limit, so `reject-publish` never takes effect. The limits also bound the dead-letter backlog that builds up while the endpoint queue does not accept messages (at-least-once dead-lettering). Alert on the depth of level queues.
- Every endpoint multiplied by every interval is one replicated quorum queue, which is the cost on the broker.
- Changing an interval after deployment creates a new queue and orphans the old one. Drain the old queue before deleting it, otherwise the messages still waiting in it are lost.
- Changing `MaxLength` or `MaxLengthBytes` on an existing level queue fails on the next declaration with `PRECONDITION_FAILED` (406).

Permissions: the bus declares topology at startup with the application user's credentials. Declaring a level queue for the first time (it carries a dead-letter exchange) needs `configure` and `read` on that queue and `write` on `amq.default`; re-declaring an existing queue needs only `configure`. Each new level queue (an interval change, a new endpoint, a recreated queue) needs `read` again at its own first declaration. If `read` has been narrowed, the next start fails with a 403 and no message is lost, so lift the narrowing for that deployment. `write` on `amq.default` allows publishing to any queue in the vhost. Since level queues are never consumed, `read` can be withheld from them with a regular expression such as `^(?!.*\.delayed-redelivery\.).*$`, but only for a user that does not create them, or after the first deployment (when another user deployed the topology or the queues already exist).

## Documentation

Full documentation: [barewire.wizardsoftware.pl](https://barewire.wizardsoftware.pl)

## License

MIT
