# BareWire.Samples.DelayedRedelivery

Demonstrates RabbitMQ **delayed redelivery** (second-level retry): a message that keeps failing in process is
parked in a level queue for a growing interval, then returned to its endpoint queue, and finally dead-lettered
when every level is used up. A downstream dependency (a carrier API) is simulated as unavailable for a
configurable time, so the whole path can be observed in about 12 seconds.

## What this sample shows

| # | Behavior | Where it lives |
|---|----------|----------------|
| 1 | **In-process retry** — one retry after 200 ms (`e.RetryCount = 1`) | `Program.cs`, `shipments` endpoint |
| 2 | **Delayed redelivery levels** — 2 s, 4 s, 6 s, only for `CarrierUnavailableException` | `Program.cs`, `e.UseDelayedRedelivery(...)` |
| 3 | **Manual level-queue topology** — `DeclareDelayedRedelivery` | `Program.cs`, `ConfigureTopology` |
| 4 | **Dead-lettering after the last level** into `shipments-dlq` | `Program.cs`, `x-dead-letter-routing-key` |
| 5 | **Redelivery counter** — `BW-DelayedRedeliveryCount` shown per attempt (diagnostics only) | `ShipmentConsumer` |
| 6 | **Per-shipment simulated outage** — two shipments take different paths in the same process | `CarrierGateway` |

## How it works

```mermaid
flowchart LR
    API["POST /shipments"] --> X["exchange shipments\n(fanout)"]
    X --> Q["queue shipments\n(quorum)"]
    Q --> C["ShipmentConsumer"]
    C -- "carrier down" --> L1["shipments.delayed-redelivery.2s"]
    C -- "carrier down" --> L2["shipments.delayed-redelivery.4s"]
    C -- "carrier down" --> L3["shipments.delayed-redelivery.6s"]
    L1 -- "TTL expires" --> Q
    L2 -- "TTL expires" --> Q
    L3 -- "TTL expires" --> Q
    Q -- "levels exhausted" --> DLQ["queue shipments-dlq"]
    DLQ --> D["DeadLetterConsumer"]
```

The simulated carrier fails for `outageSeconds` counted from the **first delivery attempt** of a shipment
(not from the HTTP request), so the result does not depend on start-up time or broker latency. While it is
down, `ShipmentConsumer` throws `CarrierUnavailableException`. The default strategy is used: every level is a
quorum queue whose message TTL equals its interval and whose dead-letter target is the endpoint queue.

Approximate timeline of a shipment whose carrier stays down (broker overhead excluded):

| Time | Event | `redeliveryCount` |
|------|-------|-------------------|
| 0 s | first attempt, retry after 0.2 s (both fail) | 0 |
| ~2 s | level 1 (one attempt) | 1 |
| ~6 s | level 2 | 2 |
| ~12 s | level 3 | 3 |
| after level 3 | dead-lettered to `shipments-dlq` | - |

By default each redelivery level runs a single attempt; the in-process retry applies only to the first delivery. Calling `FullRetryEachCycle()` on the redelivery configurator runs the full retry policy on every level, which lengthens the timeline above.

With `outageSeconds: 5` the first attempt and level 1 fail and level 2 (about 6.2 s) succeeds, so the shipment
is delivered with `redeliveryCount` 2. With `outageSeconds: 600` every level fails and the shipment is
dead-lettered.

## Topology

| Entity | Details |
|--------|---------|
| exchange `shipments` | fanout, durable; the default exchange for `PublishAsync` |
| queue `shipments` | quorum; `x-dead-letter-exchange` = default exchange, `x-dead-letter-routing-key` = `shipments-dlq` |
| queue `shipments-dlq` | quorum, durable |
| queues `shipments.delayed-redelivery.2s` / `.4s` / `.6s` | declared by `DeclareDelayedRedelivery`; quorum, TTL = interval, dead-letter back to `shipments`, `MaxLength` 10 000 |

## Running

The easiest way is via the Aspire AppHost, which provisions RabbitMQ automatically:

```bash
dotnet run --project samples/BareWire.Samples.AppHost
```

The sample listens on `http://localhost:5124` when started through its launch profile. Submit two shipments, one
whose carrier recovers after 5 seconds and one whose carrier never recovers:

```bash
curl -s -X POST http://localhost:5124/shipments \
  -H 'Content-Type: application/json' \
  -d '{"destination":"Berlin","outageSeconds":5}'

curl -s -X POST http://localhost:5124/shipments \
  -H 'Content-Type: application/json' \
  -d '{"destination":"Oslo","outageSeconds":600}'
```

Each call answers `202` with the `shipmentId`. Poll the result (about 12 seconds for the second one):

```bash
curl -s http://localhost:5124/shipments/<shipmentId>
```

```json
{
  "shipmentId": "...",
  "status": "Delivered",
  "totalAttempts": 4,
  "attempts": [
    { "attempt": 1, "redeliveryCount": 0, "outcome": "failed", "elapsedMs": 40 },
    { "attempt": 2, "redeliveryCount": 0, "outcome": "failed", "elapsedMs": 250 },
    { "attempt": 3, "redeliveryCount": 1, "outcome": "failed", "elapsedMs": 2300 },
    { "attempt": 4, "redeliveryCount": 2, "outcome": "delivered", "elapsedMs": 6300 }
  ]
}
```

The values above are illustrative. `status` is `Pending`, `Delivered` or `DeadLettered`.

## Expected output

The consumers log every attempt and the final state:

```
Shipment <id> attempt 1 (redelivery level 0) failed: carrier unavailable (message <guid>)
Shipment <id> delivered on attempt 4 (redelivery level 2) after 6300 ms (message <guid>)
Shipment <id> dead-lettered after 5 attempts - redelivery levels exhausted (message <guid>)
```

## Production notes

- **Intervals.** The intervals here are seconds to keep the demo short. Real systems typically use minutes
  or hours (for example 10 minutes, 1 hour), chosen from how long the dependency usually stays down.
- **At-least-once.** A message can be delivered more than once (a crash after the side effect but before the
  acknowledgement, a redelivery after a lost confirm). Make consumers idempotent, for example with the inbox.
- **Main queue overflow.** Give the main queue a length limit with `x-overflow: reject-publish`. Delayed copies
  count towards the limit, and the broker default `drop-head` would silently delete the oldest messages,
  including delayed copies. Never use `drop-head` here.
- **Dead-letter queue.** Do not give the DLQ `x-overflow: reject-publish` while dead-lettering uses the
  default at-most-once strategy: messages rejected by a full DLQ are lost silently. Either require
  `x-dead-letter-strategy: at-least-once` (quorum queues, with `x-overflow: reject-publish` on the source
  queue) or leave the DLQ unbounded and alert on its length.
- **Level queues** must have no consumers; give them `MaxLength` (as here) so a long outage cannot grow them
  without bound.
- **Startup validation.** The bus checks the topology when it starts and refuses to start on a mismatch, for
  example intervals of `UseDelayedRedelivery` that differ from the declared ones. See the sections "Delayed
  redelivery topology" and "Startup topology validation" in the
  [RabbitMQ transport README](../../src/BareWire.Transport.RabbitMQ/README.md).
- **Untrusted data.** Everything read from the queue is untrusted, including the shipment id and the
  `BW-DelayedRedeliveryCount` header. This sample validates the id before using it, never logs the raw value,
  and uses the counter only for display.
- **Demo limits.** One process tracks at most 1000 shipments; after that `POST /shipments` answers `503`
  (restarting the process resets the limit). Each shipment keeps at most 32 recorded attempts.
- **Demo-only switch.** `outageSeconds` and `CarrierGateway` exist only to simulate an outage. A real
  endpoint that publishes messages needs authentication and rate limiting.
- **Rollback scope.** If the publish fails, `POST /shipments` releases the slots it reserved. That covers a
  failure to enqueue the message on the bus's bounded outgoing channel; `PublishAsync` does not wait for the
  broker, so a failure on the broker side later is not covered.
- **Native strategy.** The transport also has an experimental native delivery-time strategy for brokers that
  support it. This sample does not use it.
