# Sa.Outbox.PostgreSql

## Migrating to 0.23

**Before enabling new publishers and consumers**, run `IPartitionMigrationService.MigrateAsync`.
Background migration can race the first request. For a manual upgrade from 0.22, substitute
the partitioned message table and configured column names below. Existing rows default to zero
and retain trace-level correlation.

```sql
ALTER TABLE <message_table>
  ADD COLUMN IF NOT EXISTS msg_span_id BIGINT NOT NULL DEFAULT 0,
  ADD COLUMN IF NOT EXISTS msg_trace_flags SMALLINT NOT NULL DEFAULT 0;
```

Use `IOutboxMessagePublisher.PublishAsync` for one message and `PublishBatchAsync` for a collection.
Both accept `OutboxPublishOptions` and return `ValueTask<ulong>` with the accepted count.
Acceptance inside a caller-owned transaction still requires commit. Tenant grouping is available
through extension methods.

```csharp
await publisher.PublishAsync(message, tenantId: 1, cancellationToken: ct);
await publisher.PublishBatchAsync(messages, tenantId: 1,
    options: new(TraceId: traceId), cancellationToken: ct);
```

`PublishSingle`, `Publish`, `PublishSingleWithTrace` and `IOutboxMessagePublisherWithTrace`
have been removed. Replace `AddMetadataWithTraceId` with `AddMetadata` and its optional `getTraceId`.
PostgreSQL transactions use `PgOutboxPublishOptions.InTransaction(tx, traceId)`.
Redis rejects a non-null `Context` before writing.

Trace resolution follows call options, metadata, the active W3C Activity, then a generated UUID v7.
`Guid.Empty` means no override. ASP.NET Core activities flow automatically, including when Outbox
telemetry is disabled. A trace id can correlate multiple messages. An explicit message trace id
does not change the HTTP request Activity.


**English** | [Русский](Readme-ru.md)

An AOT-compatible library for implementing the **Transactional Outbox** pattern using PostgreSQL in .NET applications. Provides guaranteed message delivery with support for multi-tenancy, concurrent processing, partitioning, and advanced consumer management.

> [!WARNING]
> Types sharing a message table, tenant and part must have distinct CLR short names. Routing uses `typeof(TMessage).Name`, so `Billing.OrderCreated` and `Warehouse.OrderCreated` collide, as do closed variants of the same generic type. Use separate tables or distinct message parts to isolate them. Separate consumer groups alone do not isolate types.

## Installation

```bash
dotnet add package Sa.Outbox.PostgreSql
```

## Contents

- [Installation](#installation)
- [What it actually looks like](#what-it-actually-looks-like) — the model compared with Redis Stream and Kafka
- [Quick Start](#quick-start-5-minutes)
- [Publishing inside a Caller Transaction](#publishing-inside-a-caller-transaction)
- [Setup](Setup/Readme.md)
  - [Per-group Settings from Configuration (`configurationKey`)](Setup/Readme.md#per-group-settings-from-configuration-configurationkey)
  - [Consumer group settings (`OutboxConsumerSettingsBuilder`)](Setup/Readme.md#consumer-group-settings-outboxconsumersettingsbuilder)
  - [Latency budget for every group at once](Setup/Readme.md#latency-budget-for-every-group-at-once)
  - [Runtime settings management](Setup/Readme.md#runtime-settings-management)
- [Message Lifecycle](Lifecycle/Readme.md)
- [Result Statuses](#result-statuses)
- [Tracking (read-only)](#tracking-read-only)
  - [Backlog metrics](#backlog-metrics)
- [Database Architecture](#database-architecture)
- [Bulk publishing](Bulk/Readme.md)
- [Requirements](#requirements)
- [License](#license)

Detailed configuration (tables, migrations, cleanup, `PgPollingSettings`) lives in [`Configuration/Readme.md`](Configuration/Readme.md).

The provider's internals each have their own readme: [`Commands/Readme.md`](Commands/Readme.md) (data-access
commands and batching), [`SqlBuilder/Readme.md`](SqlBuilder/Readme.md) (the SQL templates),
[`TypeResolve/Readme.md`](TypeResolve/Readme.md) (the type ↔ hash cache).

## What it actually looks like

By its runtime model this is closer to **Redis Stream** and **Kafka** than to the classic "outbox → broker":

| | Redis Stream | Kafka | here |
|---|---|---|---|
| Log | `XADD` into a stream | append-only partition | `__msg$` + `msg_seq` (BIGSERIAL) |
| Groups | `XGROUP` / `XREADGROUP` | consumer group | `consumer_group` in the group settings |
| Cursor | last-delivered-id per group | `__consumer_offsets` | `__offset$.group_offset_seq` per `(group, tenant)` |
| Partitioning | — | partition | `(tenant, part)` → daily leaves |
| Delivery | PEL + `XACK`, claim by timeout | poll + commit offset | `task_lock_expires_on` + `msg.Ok()/Warn()/…` |
| Ordering | within a stream | within a partition | within `(tenant, part)` |
| Retention | `XTRIM` / `MAXLEN` | time or size | `DROP PARTITION` per day |

What it is *not*: the classic "put it in the outbox, a separate relay publishes it to Kafka/RabbitMQ"
pipeline. There is no broker, no CDC/Debezium and no relay process — the PostgreSQL tables themselves
are the log and the queue, and the consumer reads straight from the database. If you need a bus, this
schema can play that role: consumer groups give the same fan-out.

What a real broker has and this does not:

- no wire protocol or client libraries — the "broker" is a PostgreSQL schema;
- no dynamic rebalancing: groups are static (registered in DI), and parallelism inside a group comes
  from `SKIP LOCKED`, not from partition assignment;
- no global ordering: it exists only within `(tenant, part)`;
- no retention by offset: retention drops whole daily partitions;
- as a bus it works only inside one database — it is shared schema, not network transport.

---

## Quick Start (5 minutes)

One complete example — copy, paste, run:

```csharp
using Microsoft.Extensions.Hosting;
using Sa.Outbox;
using Sa.Outbox.Delivery;
using Sa.Outbox.PostgreSql;
using Sa.Outbox.Publication;
using Sa.Outbox.PostgreSql.Configuration;
using Microsoft.Extensions.DependencyInjection;

IHost host = Host.CreateDefaultBuilder()
    .ConfigureServices(services => services
        .AddSaOutboxUsingPostgreSql(
            pg => pg
                .WithConnectionString("Host=localhost;Database=outbox_db;Username=postgres")
                .WithSchema("outbox")
                .WithOutboxSettings((_, settings) =>
                    settings.CleanupSettings.WithRetentionPeriod(TimeSpan.FromDays(30))),
            builder => builder
                .WithTenants((_, t) => t.WithTenantIds(1, 2, 3))
                .WithDeliveries(b => b
                    .AddDeliveryScoped<OrderConsumer, OrderCreated>((_, s) =>
                    {
                        s
                            .WithInterval(TimeSpan.FromSeconds(5))
                            .StartImmediately()
                            .WithMaxBatchSize(16)
                            .WithMaxDeliveryAttempts(3)
                            .WithLockDuration(TimeSpan.FromSeconds(10))
                            .WithLookbackInterval(TimeSpan.FromDays(7));
                    })
                ))
    )
.Build();

// PublishBatchAsync a message
var publisher = host.Services.GetRequiredService<IOutboxMessagePublisher>();
await publisher.PublishBatchAsync([
    new OrderCreated("order-42", "Premium Widget"),
    new OrderCreated("order-43", "Standard Gadget")
], tenantId: 1);

// Run (consumers will pick up messages automatically)
await host.RunAsync();


// ─── Your types ────────────────────────────────────────────────

public sealed record OrderCreated(string PayloadId, string ProductName);

public sealed class OrderConsumer : IConsumer<OrderCreated>
{
    public ValueTask ConsumeAsync(
        OutboxConsumerSettings settings,
        OutboxMessageFilter filter,
        ReadOnlyMemory<IOutboxContextOperations<OrderCreated>> messages,
        CancellationToken ct)
    {
        foreach (var msg in messages.Span)
        {
            Console.WriteLine($"[{filter.ConsumerGroupId}] {msg.Payload.ProductName}");
            msg.Ok();   // ← mark success
        }

        return ValueTask.CompletedTask;
    }
}
```

That's it. The library handles:
- Table creation & partitioning
- BINARY COPY bulk insertion
- Concurrent consumption via `SKIP LOCKED`
- Retry / postpone / error workflows
- Automatic cleanup of old partitions
- Self-bootstrapping of consumer settings into `IOutboxConsumerManager`

---

## Publishing inside a Caller Transaction

Normally every `PublishBatchAsync(...)` writes on its own connection and commits immediately (auto-commit). When the outbox write must commit **atomically** with your own database changes (the classic outbox transactionality), publish inside an `NpgsqlTransaction` you control:

```csharp
using Sa.Outbox.PostgreSql.Publication;   // PgOutboxPublisherExtensions
using Sa.Outbox.Publication;
using Sa.Data.PostgreSql;                 // IPgDataSource / PgTransaction

// Open the transaction through the base PostgreSQL data source:
IPgDataSource dataSource = services.GetRequiredService<IPgDataSource>();
await using PgTransaction sqlTx = await dataSource.BeginTransactionAsync(ct);

// Outbox rows go into the caller's transaction:
await publisher.PublishBatchAsync(events, tenantId: 1,
    options: PgOutboxPublishOptions.InTransaction(sqlTx.Transaction), cancellationToken: ct);

// ... your own inserts on sqlTx.Connection / sqlTx.Transaction ...

await sqlTx.CommitAsync(ct);     // outbox rows become visible atomically with your changes
// -- dispose without commit (or RollbackAsync) discards everything, outbox rows included
```

`PgOutboxPublishOptions.InTransaction(transaction, traceId)` creates options for both publication methods. Binary COPY uses the supplied transaction connection. The caller owns commit, rollback and disposal. Automatic retries are disabled inside external transactions.

Passing no context keeps the default auto-commit behavior. There is deliberately **no ambient/implicit scope** — the transaction is always an explicit argument.

Guards:

- The transaction must belong to the **same database** (host / port / database) as the outbox data source — a foreign transaction throws `InvalidOperationException` before anything is written.
- The connection must be open and the transaction must be its own active transaction; otherwise `InvalidOperationException`.

> **Partition bookkeeping** (`EnsureMsgParts`) always runs on the outbox's own connection, outside your transaction, so a rolled-back publish can leave an empty partition (or a type registry row) behind — harmless leftovers, cleaned up by the normal retention jobs.
>
> **Locking note:** while your transaction is open and has written to a partition, partition DDL from another publish on the same data source (e.g., a first message of a new tenant) can block until your transaction finishes. Commit (or roll back) before publishing more outside the transaction.

---

## Setup

Step-by-step setup — tenants, consumer registration, connection, serialization, poison handling,
table settings and manual job runs — in a separate document: [Setup/Readme.md](Setup/Readme.md).

## Message Lifecycle

How a message travels from `PublishBatchAsync(...)` to `Ok()` — materialization, renting, statuses and
consumer groups — in a separate document: [Lifecycle/Readme.md](Lifecycle/Readme.md).

## Result Statuses

After processing each message, call exactly one method:

| Method | When to use | Next action |
|---|---|---|
| `msg.Ok()` | Everything went fine | Status written, row is not rented again (removed with its partition) |
| `msg.Created()` | Side-effect resource created | Status written, row is not rented again |
| `msg.Accepted()` | Accepted for async processing | Status written, row is not rented again |
| `msg.NoContent()` | Processed, no data to return | Status written, row is not rented again |
| `msg.Fail(ex)` | Unrecoverable failure | Logged to `__error$`, no retry |
| `msg.Warn(ex)` | Transient issue (network, timeout) | Rented again after the batching window |
| `msg.Postpone(ts)` | Need to wait before retry | Requeued after `ts` |
| `msg.Retry(ts, reason)` | Retry with metadata | Requeued with attempt info |
| `msg.Aborted(reason)` | Intentionally skip | Marked skipped, no retry |
| `msg.ErrorMaxAttempts()` | Max attempts exhausted | Logged to `__error$`, no retry |

`Error`/`Error5xx` and `ErrorMaxAttempts` are additionally handed to `IPgOutboxPoisonHandler` before
the status is written; see [Poison Handler](Setup/Readme.md#5-poison-handler-permanent-failures).

---

## Tracking (read-only)

`IPgOutboxMessageTracker` answers "what happened to the message I published" without raw SQL. The
provider registers it for you — keyed by the outbox `scopeKey`, plus an unkeyed registration for the
default key:

```csharp
IPgOutboxMessageTracker tracker = serviceProvider.GetRequiredService<IPgOutboxMessageTracker>();

IReadOnlyList<PgOutboxMessageTrace> traces = await tracker.GetAsync(
    payloadId: orderId,
    tenantId: 1,
    part: "orders",                                  // optional partition narrowing
    fromDate: DateTimeOffset.UtcNow.AddDays(-2),     // the default window is 7 days
    cancellationToken: ct);

foreach (PgOutboxMessageTrace trace in traces)
{
    Console.WriteLine($"{trace.MessageId} seq={trace.MsgSeq} loaded={trace.IsLoaded}");

    foreach (PgOutboxDeliveryState delivery in trace.Deliveries)   // one per consumer group
    {
        Console.WriteLine(
            $"  {delivery.ConsumerGroup}: {delivery.StatusCode} attempt={delivery.Attempt} " +
            $"terminal={delivery.IsTerminal} stuck={delivery.IsStuck} " +
            $"error={delivery.ErrorType}: {delivery.ErrorMessage}");
    }
}

// The attempt timeline (finished deliveries only) from __log$:
IReadOnlyList<PgOutboxDeliveryAttempt> history = await tracker.GetHistoryAsync(
    payloadId: orderId, tenantId: 1, consumerGroup: "orders_group");

// A message published with a caller-supplied trace id (see AddMetadata):
IReadOnlyList<PgOutboxMessageTrace> traced = await tracker.GetByTraceIdAsync(
    traceId: orderTraceId, tenantId: 1, cancellationToken: ct);
```

`GetByTraceIdAsync` is the direct answer to "what happened to the message I just published" when
the publish side supplied a trace id: every message carrying that id, each with one state per
consumer group. A trace id is not necessarily unique per message — a bulk publish or a request
activity stamps one id on every message it produces — so the result can contain several messages in
publish order. The read is capped at `TrackingLimits.MaxRows` rows (one row per message and group)
and fails rather than truncating when a trace is larger; use `SearchAsync` with
`PgOutboxTaskQuery.TraceId` and page through the tasks when the trace can be big. An empty `Guid` is
rejected because it is the value of a row written before the trace-id schema upgrade.
`PgOutboxMessageTrace.TraceId` carries the id in every other tracking result as well.

What the result means:

| Field | Meaning |
|---|---|
| `Deliveries` empty | stored, but no consumer group has loaded it yet — **not** `Pending` |
| `StatusCode` + `StatusMessage` | the last outcome the consumer reported (`Pending` = loaded, not rented) |
| `Attempt` | `delivery_attempt`; `Postpone` deliberately does not increase it |
| `LockExpiresOn` | when the task becomes rentable again; `null` = no lease taken yet |
| `IsStuck` | `Processing` with an expired lease — a crashed worker, not a failure |
| `IsTerminal` | no further delivery without a manual requeue |
| `ErrorType` / `ErrorMessage` | the `__error$` row; `Warn` does not write one |
| `GetHistoryAsync` | every finished attempt, oldest first — the only view of change over time |

For a page of messages, queue health and support:

```csharp
IReadOnlyList<PgOutboxMessageTrace> page = await tracker.GetManyAsync(orderIds, tenantId: 1, ct);
IReadOnlyList<PgOutboxStatusCount> counts = await tracker.CountAsync(
    tenantId: 1, consumerGroup: "orders_group", ct);
PgOutboxMessagePayload? stored = await tracker.GetPayloadAsync(trace.MessageId, tenantId: 1, ct);
```

`GetManyAsync` is the same projection with `msg_payload_id = ANY(@ids)`, blank ids dropped and
duplicates collapsed. `CountAsync` returns one row per `(group, status)` with `Count` and `Stuck`
(`Processing` with an expired lease) — the shape a health metric wants, without reading payloads.
`GetPayloadAsync` returns the stored bytes, the payload size and the type name from `__type$`;
deserialize with the same `IOutboxMessageSerializer` the provider uses.

`SearchAsync` is the dashboard query. Its unit is a **task**, not a message — status, attempts and the
lease belong to one consumer group — and it pages by keyset, so a deep page costs the same as the first
*in OFFSET terms*: no skipped rows, just the cursor comparison (the sort itself still covers the whole
window, see below):

```csharp
IReadOnlyList<PgOutboxTaskEntry> failing = await tracker.SearchAsync(new PgOutboxTaskQuery
{
    TenantId = 1,
    ConsumerGroup = "orders_group",
    Statuses = [DeliveryStatusCode.Error501, DeliveryStatusCode.MaximumAttemptsError],
    Limit = 100,
}, ct);

// Next page: pass the cursor of the last entry, never an offset.
if (failing.Count > 0)
{
    var next = await tracker.SearchAsync(new PgOutboxTaskQuery
    {
        TenantId = 1, ConsumerGroup = "orders_group", After = failing[^1].Cursor,
    }, ct);
}
```

An empty `Statuses` collection matches nothing. Ordering is by `msg_seq`, which the task table does not
index — combine a group/status filter with a narrow window on large queues.

Set `TraceId` to page the tasks of one trace instead of collecting it through `GetByTraceIdAsync`:

```csharp
IReadOnlyList<PgOutboxTaskEntry> traced = await tracker.SearchAsync(new PgOutboxTaskQuery
{
    TenantId = 1,
    TraceId = orderTraceId,        // null = every message; Guid.Empty is rejected
    ConsumerGroup = "orders_group",
    Limit = 100,
}, ct);
```

The trace filter is read from the message table, so this query joins it; the other filters stay on
the task table. A trace can cover many messages (a bulk publish or a request activity shares one id),
which is exactly why the paged task view is the right shape for a large trace.

`trace.Stage` is the documented worst-of over the groups that loaded the message: `Failed` if any group
ended in a permanent error, otherwise `InFlight` if any group still has work scheduled, otherwise
`Settled`; `NotLoaded` when no group has taken it yet. Groups that have **not** loaded the message are
invisible to it, so match it against the storage's registry:

```csharp
IReadOnlyList<PgOutboxConsumerGroup> groups = await tracker.GetConsumerGroupsAsync(tenantId: 1, ct);
IReadOnlyList<string> missing = trace.GetMissingGroups(groups.Select(g => g.ConsumerGroup));
```

`__offset$.group_offset_seq` also shows how far each group has read: a message whose `msg_seq` is above
a group's offset has not even been handed to that group yet. A registered group that never started has
no offset row at all.

### Requeue

`IPgOutboxMessageMaintenance` (registered next to the tracker) resets a settled delivery so its group
delivers the message again:

```csharp
int reset = await maintenance.RequeueAsync(
    payloadId: orderId, tenantId: 1, consumerGroup: "orders_group");

int resetById = await maintenance.RequeueByMessageIdAsync(trace.MessageId, tenantId: 1);
```

The `PgOutboxPoisonMessage.TaskId` the poison handler already holds is the usual requeue candidate:

```csharp
int resetByTask = await maintenance.RequeueTaskAsync(poison.TaskId, tenantId: 1);
```

Only settled tasks are reset: `Pending`/`Processing`/`Postpone`/`Retry`/`Warn` are still owned by the
delivery pipeline, so a requeue never steals a live lease or cancels a scheduled retry. The group's
cursor is not touched (the task row already exists), and the requeue works only inside the group's
delivery lookback — seven days by default. Delivery stays at-least-once: the consumer sees the message
again and must be idempotent.

Caveats: `msg_payload_id` is **not unique**, so the result is a list; `msg_seq` (not the v7 id) is the
delivery order; rows older than `DropPartsAfterRetention` (30 days by default) are gone with their
partitions; a publish inside the caller's transaction is invisible to the tracker until that
transaction commits; and `msg_payload_id` is not indexed, so the lookup scans the matching daily
leaves — pass a narrow `part`/`fromDate` for large tables. The same query then joins the task window on
`task.msg_id`, which carries no index either (the task primary key leads with `task_id`), so that side
is a scan of the window's task leaves; the tenant predicate arrives through the join rather than as a
constant, so how well the partitions prune is planner-dependent — check `EXPLAIN` on a large queue
before assuming the trace lookup is cheap.

`GetAsync`/`GetManyAsync`/`GetByMessageIdAsync` fail with `InvalidOperationException` above
`TrackingLimits.MaxRows` (5000) rows rather than returning a truncated trace, and `GetHistoryAsync`
caps `limit` at the same number; `SearchAsync` keeps its own `PgOutboxTaskQuery.MaxLimit` (1000). The
bound is part of the statement, not just of the reader: the `SqlTrackMessagesBy*`/`SqlTrackMessageById*`
templates in `SqlOutboxBuilder` end with `LIMIT 5001`, so a copy executed by hand cannot return more
either — the extra row is what makes the cap fail loudly instead of truncating silently.

### Backlog metrics

The provider registers `IOutboxBacklogProbe` under its key, so the core's `outbox.backlog.messages`
and `outbox.delivery.age` gauges have data. The probe runs one `SqlTrackBacklog` statement per
consumer group, aggregating every tenant through `tenant_id = ANY(...)`; the predicates mirror
`SqlLockAndSelect` — the five rentable statuses, the group's lookback (from the start of the day) and
the batching window. Terminal tasks, and tasks older than the group's lookback (or than `MaxTaskAge`,
when it is set), are not backlog.

The measurement only reads, takes no locks, and runs at most once per 30 seconds, so it is safe on a
live queue. Its cost is not that of one rent poll, though: the rent query reads one tenant and stops
at `max_batch_size`, while the probe counts every row of the group's lookback for **every** tenant of
the provider, and a `COUNT(*)` cannot stop early — the cost grows with your tenant count, your
backlog depth and the group's lookback, and `MaxTaskAge` below is the knob for it. A missing (lazily
created) task table, or a provider with no tenants, reads as "no backlog": every requested group is
reported with a zero, not an error and not a missing series.

The measured window can be capped when reading the full lookback for every tenant is too expensive:

```csharp
services.AddSaOutboxUsingPostgreSql(pg => pg
    .WithOutboxSettings((_, settings) =>
        settings.BacklogSettings.MaxTaskAge = TimeSpan.FromHours(6)));
```

`MaxTaskAge` (unset by default) only shortens the measurement: the effective lower bound becomes the
later of the group's lookback and `now - MaxTaskAge`, so a task older than that is not counted and
`outbox.delivery.age` never exceeds it — a queue holding only stale work reads as empty. It changes
nothing else: what the delivery loop rents still comes from each group's `LookbackInterval`, and
retention from `DropPartsAfterRetention`. The value is read once, when the provider's services are
resolved, and a non-positive one fails startup validation.

---

## Database Architecture

```
📂 my_outbox (schema)
├── 📄 outbox__msg$      — Source messages (read-only, binary COPY)
├── 📄 outbox            — Task queue (read-write, SKIP LOCKED)
├── 📄 outbox__log$      — Delivery history (read-only)
├── 📄 outbox__error$    — Permanent errors (read-only)
├── 📄 outbox__type$     — Type ↔ hash registry (read-only)
└── 📄 outbox__offset$   — Consumer group offsets (advisory lock)
```

### Under the hood

| Mechanism | What it solves |
|---|---|
| **`msg_seq` (BIGSERIAL)** | Database-assigned insertion order, and **the** consumption cursor (`__offset$.group_offset_seq`). Denormalised into the task table so `RETURNING msg_seq` advances the cursor in the same statement |
| **UUID v7 message id** | Application-minted id, used as the join key between `__msg$` and the task queue. Deliberately **not** used for ordering: it comes from application clocks, which skew and get backdated |
| **BINARY COPY** | Maximum throughput for bulk message insertion |
| **SKIP LOCKED** | Multiple workers safely compete for tasks — and only for tasks. On the single cursor row "skip" would mean reporting an empty queue while a backlog exists |
| **Advisory Locks** | Offset coordination per `(consumer group, tenant)` |
| **PublishBatchAsync lock** | `pg_advisory_xact_lock` per `(tenant, part)` around the COPY — makes `msg_seq` order equal commit order, so the `max(msg_seq)` cursor cannot pass a row that is still committing |
| **Cursor index** | `(msg_seq)` on `__msg$` — turns the loader's cursor read into an index range scan instead of a Seq Scan of the whole lookback window (measured 56.8 ms → 0.166 ms on 7 × 40k rows) |
| **Daily partitions** | Pruning keeps one poll on a few leaves, and retention is a `DROP PARTITION` (indexes leave with the leaf) instead of a `DELETE` |
| **murmurHash3** | Compact type identification cached in `__type$` — see [`TypeResolve/Readme.md`](TypeResolve/Readme.md) |
| **SqlCacheSplitter** | Splits large multi-row INSERT/UPDATE statements into chunks up to the shared `DefaultMaxLen` (1024) — see [`SqlBuilder/Readme.md`](SqlBuilder/Readme.md) and [`Commands/Readme.md`](Commands/Readme.md) |

---

## Bulk publishing

Rules for high-volume publishing and what to measure in production — in a separate document:
[Bulk/Readme.md](Bulk/Readme.md).

## Migrating to 0.22

### Schema addition: `msg_trace_id`

0.22 adds the `msg_trace_id` column to the message table. An existing database receives it from the
Partitional post-hook (`SqlAddTraceIdColumnToMsgTable`), which runs on a migration pass. The column
deliberately gets no index — the trace lookup is bounded by tenant + day window and scans the
pruned leaves like the unindexed payload-id lookups (see the `__msg$` index rule in
[Bulk/Readme.md](Bulk/Readme.md)). The new binaries reference the column on every path — publish
(`COPY` list), delivery (captured reader ordinals) and all tracking projections — so on an
un-migrated database not only the trace lookup but publishing and the delivery job fail with
"column does not exist".

Order the migration pass against the rollout, depending on the setting:

- `MigrationSettings.AsBackgroundJob = true` (the default): the scheduled job runs `StartImmediate`,
  so the first pass executes right after startup — concurrently with the delivery job and any
  incoming traffic, not before them. Until it completes, publishes and deliveries fail with
  `OutboxPublishException`/missing-column errors. On a healthy database the pass is fast (the column
  gets a constant default, so PostgreSQL does not rewrite the table), but a short startup window
  remains.
- `MigrationSettings.AsBackgroundJob = false`: the job is disabled and the application owns the
  migration — call `IPartitionMigrationService.MigrateAsync` during deployment, before the new binaries serve
  traffic.

Old (0.21) binaries against the upgraded schema are safe: the `COPY` column list does not name the
new column and rows they write keep the `'{Guid.Empty}'` default — which is why `GetByTraceIdAsync`
rejects an empty `Guid`.

### Automatic cursor translation (pre-`msg_seq` deployments)

A database created before the `msg_seq` cursor has `__offset$.group_offset_seq = 0` for every group
while the legacy UUID `group_offset` still holds the real position. The migration post-hook
(`SqlTranslateLegacyCursors`) translates it in the same pass that adds the column: the live cursor
becomes `min(msg_seq among the messages above the legacy id) - 1`; when nothing sorts above the
legacy id (the group was at the head) it becomes the tenant's `max(msg_seq)`. Nothing has to be run
by hand.

The data step is guarded by `group_offset_seq = 0 AND group_offset <> empty`, so a schema-only pass
on a fresh or already-upgraded database matches no rows. A group whose translation is legitimately
`0` — its legacy cursor sorts below the first message ever inserted, which an unstarted group
initialized with a floor has — keeps matching, so the statement runs again on each migration pass
until that group advances its cursor. That re-run scans the tenant's message partitions: bounded by
retention, but not free.

The translation is conservative — a message with a higher `msg_id` but a lower `msg_seq` stays above
the boundary and is delivered, so the price is possible duplicates, never a skip (at-least-once). If
exact historical ordering matters, renumber `msg_seq` by `msg_id` as a separate one-off operation;
the cursor translation does not require it.

Two operational notes:

- `group_offset` is only read by this version. Setting `group_offset_seq = 0` by hand to replay a
  group is therefore undone by the next migration pass while the legacy column still holds the old
  position.
- On a large legacy tenant the step is one scan of that tenant's message partitions per
  `(group, tenant)` row, inside the migration run's deadline (`RunTimeout`, 10 s for the whole run
  by default). If it does not fit, the run is cancelled and retried; until it completes, a group
  that starts consuming begins at `0` and replays its history — the pre-0.22 behaviour this step
  exists to avoid. For such a database, run the migration pass with delivery disabled
  (`MigrationSettings.AsBackgroundJob = false`) before the new binaries serve traffic.

### Code changes

| Before | After |
|---|---|
| Named provider with a trailing key | Move the key first in `AddSaOutboxUsingPostgreSql("orders", pg, outbox)`. Omit it for the default provider. Recompile the application. |
| Registering one key twice | A second enabled registration throws `InvalidOperationException`. Append settings with `ConfigureSaOutboxPostgreSql`. |
| `Sa.Outbox.PostgreSql.Serialization.IOutboxMessageSerializer` | Implement `Sa.Outbox.Serialization.IOutboxMessageSerializer`. For a shared serializer use `AddSaOutbox(b => b.WithMessageSerializer<MySerializer>())`. |
| Resolving a PostgreSQL serializer without a key | Use `sp.GetRequiredKeyedService<IOutboxMessageSerializer>(OutboxScope.DefaultKey)` or the named provider key. Check how other providers read existing payloads if they inherited the default provider's codec. |
| Previous transaction extensions | Pass `PgOutboxPublishOptions.InTransaction(tx, traceId)` as `options` to `PublishAsync` or `PublishBatchAsync`. |
| `Commands.ErrorInfo`, `Services.LoadGroupResult`, `SqlBuilder.Setup` | These types are internal. Use `IPgOutboxMessageTracker` to read statuses. |
| `Sa.Outbox.PostgreSql.IdGen.IOutboxIdGenerator` | moved to `Sa.Outbox.IdGen.IOutboxIdGenerator`; update the `using` and the DI registration (the interface signature is unchanged) |
| a provider failure from `PublishBatchAsync` surfaced as its own exception (`PostgresException`, the database guard's `InvalidOperationException`) | wrapped in `Sa.Outbox.Exceptions.OutboxPublishException`; the original is `InnerException`, and `Sent`/`Items` describe the failing chunk |

- **A custom id generator**: implement `Sa.Outbox.IdGen.IOutboxIdGenerator` and register it anywhere
  in the container. The core adds the default only when no registration exists; a registration made
  after `AddSaOutbox` still wins.
- **Publishing error handling**: unwrap `InnerException` where a provider-specific type used to be
  caught. On the transaction path `Sent` counts accepted messages, not committed ones — the whole
  transaction rolls back.

## Migrating 0.17 → 0.18 (existing deployments)

**The database schema does not change.** The tables, columns, partitions, `__offset$` and the
`msg_seq` cursor are the same; `OutboxRentToken` lives in memory only. No data migration is needed.

### Code changes

| Before | After |
|---|---|
| `IOutboxBulkWriter`: 4 overloads, the legacy one abstract | one abstract `InsertBulk(batch, context, ct)`; the legacy overloads and `OutboxMessage<T>` are removed |
| `OutboxDeliveryMessage<T>(OutboxId, OutboxMessage<T>, DeliveryInfo)` | a flat record `(OutboxId, PayloadId, Payload, PartInfo, DeliveryInfo, RentToken)` |
| `IOutboxPlugin` (commented out) | `AddOutboxProvider(descriptor, builder)` |
| — | `IOutboxProviderRegistry`, `IOutboxPublisherResolver`, `IOutboxHealth` |

- **A custom writer** (if any): implement `InsertBulk(batch, context, ct)` and register it with
  `AddOutboxProvider(...).WithBulkWriter(sp => new MyWriter(...))`.
- **A custom consumer** keeps working: string keys and the string overloads of
  `IOutboxConsumerManager` are preserved.
- The PG/Redis packages are already on the new contracts — an application that only uses
  `AddSaOutbox`/`AddSaOutboxUsingPostgreSql` and `IOutboxMessagePublisher` needs no changes.

### Registration

- The default provider key stays `"outbox"`; its unkeyed aliases are kept:
  `IOutboxMessagePublisher`, `IOutboxProviderRegistry`, `PgOutboxSettings` (+ components),
  `PgPollingSettings`, `IDatabase` (Redis), and the three storage contracts. Existing code that
  resolves them without a key keeps working.
- New one-call overload: `AddSaOutboxUsingPostgreSql(cfg, outbox)`, with `scopeKey` written once.
- `WithOutboxSettings`/`WithPolling` actions are now per provider; one registration no longer affects
  a second provider.

### Adding a second PG provider

1. Give it **its own schema** (or its own table names):
   `WithOutboxSettings((_, s) => s.TableSettings.WithSchema("billing"))`.
2. The startup `PgMultiProviderGuard` fails when two providers point at the same tables (every
   message would be delivered twice), i.e. the same `(host, port, database)` with the same
   schema/table names.
3. The second provider's partitions are created by its own migration job (in its own schema).
4. Consumer groups may now share an id across providers: the manager and consumers are addressed by
   `(providerKey, groupId)`; the string overloads throw an ambiguity error.

### Moving an existing outbox to a non-default key

- The PG storage does not change: same schema/tables/cursors, so stored messages and offsets are read
  as before.
- The data source becomes keyed (`AddSaPostgreSqlDataSource(key, ...)`); a borrowed unkeyed
  `NpgsqlDataSource` is still found through `PgDataSourceResolver`.
- The schedule and the partitional module move to the new scope key.

### Rollback

0.18 writes no new schema, so rolling back to 0.17 is safe. The only trace is the second provider's
tables if it already created partitions; they simply stay unused.

> Redis: moving an existing provider to a non-default key changes the stream prefix
> (`sa:outbox` → `sa:outbox:{key}`). Set the prefix explicitly via `WithOutboxSettings` to keep the old
> keys.

## Requirements

- **.NET 10.0** or higher
- **PostgreSQL 15+**
- Compatible with **Native AOT**

## License

MIT
