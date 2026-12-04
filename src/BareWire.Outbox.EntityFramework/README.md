# BareWire.Outbox.EntityFramework

Entity Framework Core provider for BareWire Outbox with SQL Server, PostgreSQL, and SQLite support.

## Installation

```bash
dotnet add package BareWire.Outbox.EntityFramework
```

## Usage

```csharp
services.AddBareWireOutbox(
    options => options.UseNpgsql(connectionString),
    outbox =>
    {
        outbox.PollingInterval = TimeSpan.FromSeconds(1);
        outbox.OutboxLockTimeout = TimeSpan.FromSeconds(30);
        outbox.OutboxRetention = TimeSpan.FromDays(7);
        outbox.AutoCreateSchema = true;
    });
```

## Delivery Guarantees

BareWire Outbox provides **exactly-once-claim per row** within a single polling cycle:
each pending outbox row is claimed by exactly one dispatcher instance at a time.
End-to-end delivery remains **at-least-once** — the consumer side must be idempotent
(use `InboxFilter` / `BareWire.Outbox`'s inbox deduplication to achieve exactly-once processing).
The inbox `ProcessedAt` marker is committed **atomically** within the same transaction as the
consumer's business state and buffered outbox messages, so a crash after the business commit
cannot leave a message reprocessable (see ADR-033).

### PostgreSQL: consumer business writes — single-commit vs 2PC

The atomic commit above uses a `System.Transactions.TransactionScope` on providers that support ambient
transactions (PostgreSQL, SQL Server); SQLite uses an explicit local transaction instead (see below). The middleware pins **one**
physical connection for its own inbox/outbox writes, so the common case stays single-connection. But a
frequent pattern is for the **consumer to also persist business state through its own `DbContext`**
inside the same transaction. How that second write enlists decides whether the commit is one phase or
two:

- **Two physical connections → two-phase (prepared) commit.** If the consumer's `DbContext` opens its
  own connection, `TransactionScope` enlists two resources and escalates to a 2PC. PostgreSQL ships with
  `max_prepared_transactions = 0` (prepared transactions disabled), so the consume aborts with
  `55000: prepared transactions are disabled` and the message is retried until dead-lettered. Enabling it
  (start Postgres with `-c max_prepared_transactions=100`) makes it work, but a prepared commit is also
  **slower** — an extra `PREPARE` / `COMMIT PREPARED` round-trip and fsync per message.

- **One shared connection → single-phase commit (recommended).** Have the consumer's `DbContext` use the
  **same** connection the middleware already pinned for the in-flight message, exposed via
  `IOutboxConnectionAccessor`. One physical connection enlists exactly once, so the business write, the
  buffered outbox messages, and the inbox marker all commit in a single local transaction — **faster**,
  and with **no** `max_prepared_transactions` requirement at all.

Wire the consumer's `DbContext` to prefer the shared connection, falling back to a standalone connection
outside a consume operation (startup schema creation, HTTP request handlers, background jobs):

```csharp
services.AddDbContext<MyConsumerDbContext>((sp, options) =>
{
    // System.Data.Common.DbConnection — non-null only while the outbox middleware is processing
    // a message on the current async flow; null on startup / HTTP / background paths.
    DbConnection? shared = sp.GetRequiredService<IOutboxConnectionAccessor>().Current;
    if (shared is not null)
        options.UseNpgsql(shared);            // share the outbox connection → single-phase commit
    else
        options.UseNpgsql(connectionString);  // standalone connection
});
```

> Use the `(IServiceProvider, DbContextOptionsBuilder)` overload so EF builds the options **per scope** —
> each per-message consumer scope then binds to the live pinned connection. The consumer keeps calling
> `SaveChangesAsync()` as usual; because it runs inside the middleware's `TransactionScope`, its write
> commits atomically with the outbox and inbox writes — now as one single-phase commit.

### SQLite: explicit local transaction (development and testing)

SQLite has no `System.Transactions` support, so on SQLite the middleware does **not** use a
`TransactionScope`. It opens an explicit local database transaction on the pinned connection instead
(`ReadUncommitted`, which Microsoft.Data.Sqlite turns into a deferred `BEGIN`, so the write lock is taken
only at the first write rather than for the whole handler). The inbox `ProcessedAt` marker and the buffered
outbox messages commit or roll back together, exactly as on the other providers, and no
`ConfigureWarnings(... AmbientTransactionWarning ...)` suppression is needed. Other providers keep using
the `TransactionScope` described above.

A consumer `DbContext` that shares the pinned connection (`IOutboxConnectionAccessor.Current`) **must** also
join the transaction through `IOutboxConnectionAccessor.CurrentTransaction`, because Microsoft.Data.Sqlite
rejects commands on a connection that has an open local transaction the command is not enlisted in:

```csharp
services.AddDbContext<MyConsumerDbContext>((sp, options) =>
{
    DbConnection? shared = sp.GetRequiredService<IOutboxConnectionAccessor>().Current;
    options.UseSqlite(shared ?? new SqliteConnection(connectionString));
});

// In the consumer, before the first write:
var accessor = serviceProvider.GetRequiredService<IOutboxConnectionAccessor>();
if (accessor.CurrentTransaction is { } transaction)
    await myDbContext.Database.UseTransactionAsync(transaction, cancellationToken);
```

> **Breaking change for SQLite users.** A consumer `DbContext` that shares `Current` on SQLite must now
> call `Database.UseTransaction(accessor.CurrentTransaction)` (as above). Previously the shared
> connection had no open transaction, and the warning suppression silently made the commit non-atomic.
> `CurrentTransaction` is `null` on providers that use a `TransactionScope`, so the same code is safe there.

Things to know on SQLite:

- **The transaction belongs to the middleware.** Never call `Commit`, `Rollback` or `Dispose` on
  `CurrentTransaction`, and never call `Database.CommitTransactionAsync()` after `UseTransaction`. If the
  consumer ends the transaction, the middleware throws `InvalidOperationException` instead of silently
  losing the exactly-once guarantee.
- **WAL: start with a write.** In WAL mode a transaction that reads first and then writes can fail with
  `SQLITE_BUSY_SNAPSHOT` if another connection committed in between. Have the consumer perform a write
  before (or without) reading data that another writer may change.
- **Shared cache is not supported** for consume transactions. With `Cache=Shared`, `ReadUncommitted`
  enables `PRAGMA read_uncommitted = 1`, which allows dirty reads between connections that share the cache.
- A consumer that opens its **own** connection to the same SQLite file may wait for the write lock held by
  the pinned connection.
- SQLite remains for development and testing only (`AllowNonAtomicProvider = true`, single dispatcher
  instance) — see below.

> **Do not suppress `AmbientTransactionWarning` on a provider other than SQLite.** On a provider that
> supports ambient transactions, suppressing the warning silently disables atomicity of the consume
> transaction. This is unsupported.

Every BareWire outbox sample whose consumer persists business state — `OrderedConsumers`,
`TransactionalOutbox`, `InboxDeduplication` — uses this single-commit pattern, so the samples need no 2PC
and the Aspire AppHost runs PostgreSQL with the default `max_prepared_transactions = 0`.

## Horizontal Scaling and Row Claims

When running multiple dispatcher instances (horizontal scaling), each `GetPendingAsync` call
atomically claims a batch of rows using `FOR UPDATE SKIP LOCKED` on PostgreSQL.
Claimed rows are invisible to other instances until the claim expires.

A row is claimable when:
- `DeliveredAt IS NULL` — the row has not yet been delivered, AND
- `LockedAt IS NULL` (unclaimed) OR `LockedAt < NOW() - OutboxLockTimeout` (lock expired)

`NOW()` here is read on the application side from the `TimeProvider` registered in the DI container
(`TimeProvider.System` unless you register your own before calling `AddBareWireOutbox`). That clock must
track real UTC time with a zero offset, clock skew between instances must stay well below
`OutboxLockTimeout`, and a test clock must never be registered in a production host.

### Crash Recovery

If a dispatcher instance crashes between claiming rows and publishing them to the broker,
the claimed rows remain locked with a stale `LockedAt` timestamp. Once `OutboxLockTimeout`
elapses, another healthy dispatcher instance re-claims and re-publishes those rows.

This ensures **no message is permanently lost** due to instance failure.

### Startup Safety

The dispatcher claims and publishes nothing until the host has **fully started**: it gates its first poll
on `IHostApplicationLifetime.ApplicationStarted`, which fires only after every hosted service's `StartAsync`
has completed successfully. If startup aborts (a later hosted service throws, or the host is stopped
mid-startup), `ApplicationStarted` never fires — so an instance that never became healthy publishes no
messages and marks no rows delivered. The startup guards (atomic-provider and, under `PerKey`, the
ordering-dialect check) are registered **before** the dispatcher, so they run — and can fail fast — before
any outbox side effect.

### Polling Cost and Backlog Drain

When the outbox is idle — or the pending backlog is smaller than `DispatchBatchSize` — each polling
cycle issues a short, fixed sequence of statements per instance and then waits `PollingInterval` before
the next cycle: one indexed read of the rows the instance still owns, two claim `UPDATE`s (new rows,
then due retries — see [Fair Claim](#fair-claim-new-rows-and-retries)), a third claim `UPDATE` only when
new rows are backlogged and fewer retries are due than reserved, and the `SELECT` of the claimed batch.
An `UPDATE` that matches no rows writes nothing. At the default `PollingInterval` of `1s` that is a few
cheap statements per second per instance at steady state. For low-throughput deployments — or when
running many instances — raise `PollingInterval` to reduce steady-state idle write/WAL load on the
shared `OutboxMessages` table.

Under a backlog larger than `DispatchBatchSize` the dispatcher **drains**: as long as each batch is
full and every row is confirmed by the broker, it claims and sends the next batch **immediately**,
without waiting `PollingInterval` — so a single instance is not capped at
`DispatchBatchSize / PollingInterval`. The drain runs in **bounded bursts**: after a fixed internal cap
of consecutive full-and-confirmed batches (currently 10) the loop yields one `PollingInterval` before
resuming. This holds catch-up to roughly `cap × DispatchBatchSize` per `PollingInterval` (≈10× the timer
ceiling at the defaults), so a large backlog cannot become an unbounded tight loop that churns one
broker channel and one claim-`UPDATE` per batch as fast as the process can spin. The first claim after a
nacked, empty, partial, or burst-capped batch *is* paced by `PollingInterval` (so a failing broker is
retried no faster than once per `PollingInterval`, never hammered). In short, `PollingInterval` bounds
the **idle poll rate** and the **retry backoff**, and together with the burst cap bounds the
**catch-up ceiling** — it is not a per-batch throttle during an active drain burst. To further cap
catch-up load against a shared store/broker, keep `DispatchBatchSize` modest and provision for the
recovery burst.

### Nacked Rows (Partial Send Failures)

Rows the broker does not confirm (nacks) are **explicitly released** as soon as the batch completes —
they never wait for `OutboxLockTimeout`, which is only the fallback for a dispatcher that *crashes*
mid-send (see [Crash Recovery](#crash-recovery)). A released row is not re-claimed immediately, though:
it is **deferred**, and no instance claims it again before its deferral has elapsed.

- The first deferral is one `PollingInterval`; each further rejection of the same row doubles it, up to
  `OutboxLockTimeout`.
- Each row gets up to +20% jitter on top of its deferral, so rows nacked together (e.g. during a broker
  outage) do not all return in a single wave.
- `RetryCount` counts how many times the broker rejected the row.
- A permanently failing ("poison") row is therefore retried at most about once per `OutboxLockTimeout`
  per row, instead of every poll cycle. Bounded retry / dead-lettering is not built in — add poison-message
  handling upstream if a row can fail indefinitely.

With `OrderingMode.PerKey`, rows the broker did not reject but that are held back only because an
earlier row of the same key was nacked are released **immediately**, without a deferral and without
incrementing `RetryCount`; the per-key ordering still keeps them behind that earlier row.

### Fair Claim (New Rows and Retries)

Each claim cycle splits its batch between two classes of rows, so neither can starve the other:

- **New rows** — never claimed (`LockedAt IS NULL`), claimed oldest first (by `Id`). They get
  `N − R` reserved slots, where `N` is the batch capacity and `R = max(1, ⌊N / 4⌋)` (25 of 100 at the
  default `DispatchBatchSize`). Any number of permanently rejected rows therefore cannot stop fresh
  messages: every cycle with new rows waiting moves at least `N − R` of them.
- **Due retries** — nacked rows whose deferral has elapsed and claims abandoned by a crashed instance
  (`LockedAt < now − OutboxLockTimeout`), claimed in **due-time order** (earliest `LockedAt` first).
  They get the remaining capacity — at least `R` slots whenever any retry is due. A permanently rejected
  row is re-stamped on every attempt and moves to the back of the retry queue, so it cannot keep a row
  rejected only once, or an abandoned claim, waiting behind it.
- Capacity one class leaves unused goes to the other (new rows top up an under-used retry share, retries
  fill the batch when few new rows are waiting).
- With a batch capacity of **1** the batch cannot be split: when both classes are waiting, each cycle
  gives the slot to one of them, and successive contested cycles alternate between the two classes
  (the first contested cycle of a process serves the new-rows class), so both keep making progress.
  On a provider without a matching atomic dialect (the client-side fallback claim — SQLite, or any
  provider used with `AllowNonAtomicProvider = true`), the alternation only advances when both classes
  actually have candidates, so contested cycles alternate strictly. On the atomic dialect path
  (PostgreSQL and custom dialects), the store cannot tell before claiming whether both classes are
  waiting, so the alternation advances on every single-slot cycle regardless — a waiting class is
  therefore served within at most two consecutive single-slot cycles. Either way the alternation is
  per dispatcher process (one shared turn per service provider), not shared across processes.
- **Carry-forward limit:** rows the instance still owns from an earlier cycle — for example a batch whose
  send threw and was never released — count against `N` while their lock is valid. An instance never
  holds more than `N` rows with a valid lock, so a failing instance does not claim a fresh batch on every
  cycle. Once an owned row's lock expires it counts as a due retry again: any instance may claim it, and
  its former owner sends it only after re-claiming it.

The built-in PostgreSQL dialect serves both classes from the existing `IX_OutboxMessages_Claim` index as
ordered range scans (no sort, no additional index, no migration). A custom dialect gets the same
fairness for new rows, but its retries are claimed through its `GetClaimSql` in `Id` order — see
[Custom SQL Dialect](#custom-sql-dialect).

## Configuration Options

| Option | Default | Description |
|--------|---------|-------------|
| `PollingInterval` | `1s` | How often the dispatcher polls for pending rows. |
| `DispatchBatchSize` | `100` | Maximum rows claimed per polling cycle. |
| `OutboxLockTimeout` | `30s` | How long a claim is held before it expires and another instance may re-claim. |
| `OutboxRetention` | `7 days` | How long delivered rows are retained before cleanup removes them. |
| `InboxLockTimeout` | `30s` | How long an inbox deduplication lock is held. |
| `InboxRetention` | `7 days` | How long processed inbox entries are retained. |
| `CleanupInterval` | `1h` | How often the cleanup service removes expired rows. |
| `AutoCreateSchema` | `false` | When `true`, creates tables automatically at startup. |
| `AllowDegradedOrdering` | `false` | When `OrderingMode` is `PerKey` on a dialect without native head-of-line ordering, startup **fails fast**. Set `true` to downgrade to a warning and accept passthrough (possibly out-of-order) delivery. |

### Validation Rules

The following invariants are enforced at startup:

- `OutboxLockTimeout > TimeSpan.Zero`
- `OutboxRetention > OutboxLockTimeout` — prevents stale locks surviving the cleanup window
- `OutboxLockTimeout >= 3 * PollingInterval` — the lock must survive at least one full
  poll-publish-confirm cycle; setting it too low re-introduces duplicate delivery

When an endpoint uses `UseDelayedRedelivery`, each delayed redelivery level must be at least `InboxLockTimeout + max(5 s, 10 %)` (35 s with the defaults) and the schedule total must stay below `InboxRetention`; otherwise bus start fails with `BareWireConfigurationException`. Keep the schedule well below `InboxRetention`, and keep `InboxLockTimeout` above the longest consumer run time including in-process retries, or the message may be processed twice.

## Schema — Existing Databases

The repository uses `IRelationalDatabaseCreator.CreateTablesAsync` for fresh databases
(no EF migrations). For existing databases, apply the following `ALTER TABLE` manually:

```sql
ALTER TABLE "OutboxMessages" ADD COLUMN "LockedAt" timestamptz NULL;
ALTER TABLE "OutboxMessages" ADD COLUMN "LockedBy" varchar(256) NULL;

-- PostgreSQL only (partial index for claim query performance):
CREATE INDEX IF NOT EXISTS "IX_OutboxMessages_Claim"
  ON "OutboxMessages" ("DeliveredAt", "LockedAt", "Id")
  WHERE "DeliveredAt" IS NULL;

-- All providers (supports the post-claim SELECT: WHERE "LockedBy" = ? AND "DeliveredAt" IS NULL):
CREATE INDEX IF NOT EXISTS "IX_OutboxMessages_LockedBy"
  ON "OutboxMessages" ("LockedBy", "DeliveredAt", "Id");
```

For SQLite (testing/development), a composite index without the partial filter is used:

```sql
CREATE INDEX IF NOT EXISTS "IX_OutboxMessages_Claim"
  ON "OutboxMessages" ("DeliveredAt", "LockedAt", "Id");
CREATE INDEX IF NOT EXISTS "IX_OutboxMessages_LockedBy"
  ON "OutboxMessages" ("LockedBy", "DeliveredAt", "Id");
```

## Ordering (PerKey)

By default, outbox rows are dispatched in arbitrary order (`OrderingMode.None`).
The `OrderingMode.PerKey` mode enforces **head-of-line ordering per key**: within a key group,
only the oldest undelivered row may be claimed in each polling cycle.
Rows without a key (`OrderingKey IS NULL`) always pass through in parallel without ordering.

### Configuration

```csharp
services.AddBareWireOutbox(
    options => options.UseNpgsql(connectionString),
    outbox =>
    {
        outbox.OrderingMode = OrderingMode.PerKey;

        // REQUIRED when PerKey is active — no implicit default.
        // Choose a header that is stable per aggregate/stream (e.g. aggregate-id).
        // Omitting this throws BareWireConfigurationException at startup.
        outbox.OrderingKeyHeaderName = "aggregate-id";
    });
```

`OrderingKeyHeaderName` must be set explicitly — there is no default value.
At startup, if `OrderingMode` is `PerKey` and `OrderingKeyHeaderName` is null, empty, or
whitespace, `BareWireConfigurationException` is thrown.
Keys longer than 256 characters are stored as keyless (`NULL`) — they are never truncated, because
truncation would silently merge distinct long keys into a single head-of-line group.

### Choosing a key header

`correlation-id` is only an example, not the recommended default.
It orders correctly **only when it is stable per aggregate** and the same value is set on every
message in the stream.
When `correlation-id` is unique per message (the common case for request correlation), each row
forms its own group: ordering adds no benefit and the `IX_OutboxMessages_Ordering` index grows
to one entry per row (maximum size and write amplification, zero gain).

### Additive migration for existing databases

When enabling `PerKey` on a database that already has the outbox schema, apply the following
additive, no-backfill DDL.
The new `OrderingKey` column is `NULL`-able, so existing rows remain valid (they become keyless /
passthrough) — no downtime or backfill is required.

```sql
-- Add the nullable OrderingKey column (existing rows become keyless, no backfill needed):
ALTER TABLE "OutboxMessages" ADD COLUMN "OrderingKey" varchar(256) NULL;

-- PostgreSQL only — partial index for the NOT EXISTS claim predicate performance:
CREATE INDEX IF NOT EXISTS "IX_OutboxMessages_Ordering"
  ON "OutboxMessages" ("OrderingKey", "Id")
  WHERE "DeliveredAt" IS NULL;
```

For SQLite (testing/development) no additional index is needed for `PerKey` — the store applies
a client-side head-of-line filter before the `LIMIT`.

### Per-transport end-to-end condition

The outbox guarantees only **ordered hand-off to the broker per key**.
End-to-end ordering at the consumer requires **additional transport configuration**:

| Transport | Required configuration |
|-----------|----------------------|
| Kafka | Route messages with the same key to the same partition (partition key = ordering key). |
| SQS FIFO | Set `MessageGroupId` = ordering key. |
| Azure Service Bus | Use sessions (`SessionId` = ordering key). |
| Google Pub/Sub | Enable `enable_message_ordering`; set `ordering_key` on each message. |
| RabbitMQ | Single-active-consumer per queue, or careful requeue policy. |

A transport that does not declare `TransportCapabilities.OrderingKeys` (or the equivalent native
ordering primitive) will **not** honor end-to-end order even when the outbox emits rows in order.

### Custom SQL dialects and PerKey

If you implement a custom `IOutboxSqlDialect` (e.g. for SQL Server) and want `PerKey` ordering, you must
do **two** things: (1) **override the 5-argument `GetClaimSql` overload** to emit a head-of-line predicate
for `PerKey`, and (2) **declare the capability** by returning `true` from
`SupportsPerKeyHeadOfLineOrdering`. The default interface implementation delegates to the 4-argument
overload (passthrough — no ordering) and the capability flag defaults to `false`. When `PerKey` is active,
that dialect is the **active claim path** (its `ProviderName` matches the active EF Core provider), and it
does not declare `SupportsPerKeyHeadOfLineOrdering`, startup **fails fast** with a
`BareWireConfigurationException` so messages are never silently delivered out of order.

The guard is **provider-aware**: it only enforces the capability when your dialect actually runs. If the
active provider has *no* matching dialect — for example SQLite single-instance with
`AllowNonAtomicProvider = true` — the store uses the client-side fallback claim, which enforces head-of-line
ordering itself (it filters to each key's oldest undelivered row before the `LIMIT`). `PerKey` therefore
starts cleanly on a fallback provider with no dialect capability and **without** `AllowDegradedOrdering`; the
capability requirement applies only to the dialect on the path that actually claims rows.

Capability is an **explicit declaration**, never inferred from the SQL text: a dialect whose claim SQL
merely *differs* from the `None` variant — but still lacks a real head-of-line predicate — is rejected
unless it declares the flag. (A SQL-text diff would be cosmetic and could give false confidence on this
public extension boundary.) Conversely, declaring the flag is **not** a bypass either: a dialect that
declares `SupportsPerKeyHeadOfLineOrdering` but whose `PerKey` claim SQL is identical to its `None` SQL
(it set the flag but never overrode the 5-arg method) is also rejected at startup — identical claim SQL
cannot enforce head-of-line ordering. Set `AllowDegradedOrdering = true` to downgrade the failure to a
startup warning and accept passthrough ordering.

> **Trust boundary.** These startup checks catch *accidental* misconfiguration (an undeclared capability,
> or a declared capability backed by passthrough SQL). They **cannot** verify that a custom dialect's
> `PerKey` SQL actually enforces head-of-line ordering — that is undecidable from outside the dialect. A
> dialect that declares `SupportsPerKeyHeadOfLineOrdering` and emits superficially different but
> semantically incorrect SQL will pass startup and may still deliver same-key messages out of order.
> **You are responsible for the correctness of your head-of-line predicate.** If you need a
> guaranteed-correct implementation, use a framework-provided dialect (PostgreSQL today).

```csharp
public sealed class SqlServerOutboxSqlDialect : IOutboxSqlDialect
{
    public string ProviderName => "Microsoft.EntityFrameworkCore.SqlServer";

    // Declares that the 5-arg overload below emits a real head-of-line predicate.
    // Required for PerKey — without it, startup fails fast.
    public bool SupportsPerKeyHeadOfLineOrdering => true;

    // 4-arg: used by None mode — bit-identical to pre-PerKey behavior.
    public FormattableString GetClaimSql(
        string instanceId, DateTimeOffset now, DateTimeOffset staleCutoff, int batchSize)
        => /* ... */;

    // 5-arg: MUST be overridden with a head-of-line predicate for PerKey ordering.
    public FormattableString GetClaimSql(
        string instanceId, DateTimeOffset now, DateTimeOffset staleCutoff, int batchSize,
        BareWire.Abstractions.Outbox.OrderingMode orderingMode)
        => orderingMode == BareWire.Abstractions.Outbox.OrderingMode.PerKey
            ? /* head-of-line SQL */
            : GetClaimSql(instanceId, now, staleCutoff, batchSize);
}
```

### SECURITY WARNING — Head-of-line denial of service (SEC-1)

> **MUST read before enabling `PerKey` with untrusted key sources.**

When `OrderingKeyHeaderName` points to a header that an external message producer controls,
an attacker can send **one permanently undeliverable message** with a chosen key.
That message becomes the head of its key stream and **permanently stalls all ordered delivery
for that key**.
The blocked head is retried on every polling cycle at frequency `1 / PollingInterval`,
consuming CPU and database write load proportional to the number of blocked keys.

**Recommendation:** Do **not** enable `OrderingMode.PerKey` in production with keys from
untrusted sources until bounded-retry with park/dead-letter (`MaxDeliveryAttempts`, R7.8)
is available.
R7.8 will cap the retry count per head and park permanently stuck rows, bounding the blast
radius of a head-of-line attack to a configurable number of retries.

Until R7.8 lands, restrict `PerKey` to scenarios where the ordering-key header is set by
**trusted, internal code** only (e.g. your own domain event publisher, not a message gateway
that forwards headers from external clients).

## Custom SQL Dialect

By default, the PostgreSQL dialect (`PostgresOutboxSqlDialect`) uses `FOR UPDATE SKIP LOCKED`.
The store invokes a dialect's atomic claim **only when its `IOutboxSqlDialect.ProviderName` matches
the active EF Core provider**; a provider without a matching dialect uses a non-atomic client-side
fallback (safe for a single dispatcher instance / testing, not for multi-instance production).

To get an atomic claim on another provider, implement `IOutboxSqlDialect` — set `ProviderName` to
your provider's name and return provider-appropriate claim SQL — and register it **before** calling
`AddBareWireOutbox`:

```csharp
public sealed class SqlServerOutboxSqlDialect : IOutboxSqlDialect
{
    public string ProviderName => "Microsoft.EntityFrameworkCore.SqlServer";

    public FormattableString GetClaimSql(
        string instanceId, DateTimeOffset now, DateTimeOffset staleCutoff, int batchSize)
        => /* UPDATE ... SET LockedAt/LockedBy WHERE Id IN (SELECT TOP(n) ... WITH (UPDLOCK, READPAST)) */;
}

services.AddSingleton<IOutboxSqlDialect, SqlServerOutboxSqlDialect>(); // wins over the default (TryAdd)
services.AddBareWireOutbox(options => options.UseSqlServer(connectionString));
```

Contract of `GetClaimSql` that a custom dialect must honor:

- The eligibility predicate is exactly `DeliveredAt IS NULL AND (LockedAt IS NULL OR LockedAt < staleCutoff)`,
  claimed in ascending `Id` order. `staleCutoff` is **not** always `now − OutboxLockTimeout`: to claim only
  new rows the store passes a cutoff older than any lock (`DateTimeOffset.UnixEpoch`).
- The statement must report the number of rows it claimed as its affected-row count. A negative count
  (for example with `SET NOCOUNT ON`) is treated as a full batch, which only shrinks the remaining steps
  of that cycle; an under-reported count lets that cycle claim more than intended.
- The store calls it two to three times per cycle (new rows, then retries, then an optional top-up).
- Limitation: a custom dialect keeps claims correct and new rows fair, but retries are claimed in `Id`
  order. Under a large cohort of permanently rejected rows with low ids, younger retries and abandoned
  claims can wait until that cohort shrinks. The due-time ordering of retries is available only with the
  built-in dialect.

## Startup Fail-Fast Guard (Atomic-Provider Requirement)

At host startup, `OutboxProviderAtomicityChecker` verifies that both the registered
`IOutboxSqlDialect` and `IInboxSqlDialect` have a `ProviderName` matching the active EF Core
provider. If either dialect does not match, the host throws `BareWireConfigurationException`
and refuses to start.

This prevents the silent non-atomic fallback from activating in multi-instance deployments,
where it would break claim/dedup invariants and cause duplicate message delivery.

### Single-instance / testing opt-out

For single-instance deployments or test environments using a provider without a matching atomic
dialect (e.g. SQLite), set `AllowNonAtomicProvider = true`:

```csharp
services.AddBareWireOutbox(
    options => options.UseSqlite("DataSource=:memory:"),
    outbox =>
    {
        outbox.AllowNonAtomicProvider = true; // single-instance / testing only — see warning below
        outbox.AutoCreateSchema = true;
    });
```

**Warning:** `AllowNonAtomicProvider = true` activates the non-atomic client-side fallback.
A startup Warning is logged (EventId 7601) identifying the active provider and both dialect names.
This option is safe only when a single dispatcher instance is running. Never use it in
multi-instance production deployments.

### SQL Server

SQL Server requires a user-supplied `IOutboxSqlDialect` and `IInboxSqlDialect` with
`ProviderName = "Microsoft.EntityFrameworkCore.SqlServer"`. Register them before calling
`AddBareWireOutbox` so that `TryAddSingleton` keeps your registration. Without a custom dialect,
the startup guard throws `BareWireConfigurationException` (default dialects target PostgreSQL).

## Supported Databases

- **PostgreSQL** — full atomic claim with `FOR UPDATE SKIP LOCKED` (recommended for production)
- **SQL Server** — supply custom `IOutboxSqlDialect` and `IInboxSqlDialect` (see above)
- **SQLite** — client-side claim; set `AllowNonAtomicProvider = true`; not suitable for multi-instance production use

## Documentation

Full documentation: [barewire.wizardsoftware.pl](https://barewire.wizardsoftware.pl)

## License

MIT
