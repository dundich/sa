# Requeue messages and monitor backlog

[← Sa.Outbox.PostgreSql](Readme.md) · [Русский](Recovery-ru.md)

## Requeue

A replay creates a new Pending task in the current partition. The original task,
attempts, delivery log and cursor are preserved.

```csharp
var maintenance = provider.GetRequiredKeyedService<IPgOutboxMessageMaintenance>(scopeKey);
var result = await maintenance.RequeueAsync(orderId, 42, consumerGroup: "orders",
    fromDate: start, cancellationToken: ct);
Console.WriteLine((result.Created, result.MessageExpired));
var next = await maintenance.RequeueTaskAsync(completedSuccessorId, 42, cancellationToken: ct);
```

Payload and message-id calls target initial tasks only. To repeat a completed replay,
supply its own task ID. Requeue is **non-idempotent**. Every matching invocation schedules a new task, including concurrent invocations. The UI must prevent accidental double submissions. Verify the outcome before retrying an ambiguous commit. Tracking shows all matching tasks within the window. Stage retains its error precedence, so a failed original remains visible even during a new delivery. A payload can match multiple
messages and groups. The search window selects predecessor task dates, defaulting to seven
days. Widen it to select older tasks. A replay can load an older original outside LookbackInterval.
A missing original, active task or unknown status creates no successor. Consumers must be idempotent.

All tasks receive positive `task_id` values from one sequence. Rental uses ascending ID order with no replay priority. The tracker exposes the immediate source task as `ParentTaskId`, which is `null` for primary tasks. Retry and Postpone keep the same ID and parent.

## Backlog metrics

The provider registers `IOutboxBacklogProbe` under its key, so the core's `outbox.backlog.messages`
and `outbox.delivery.age` gauges have data. The probe runs one task query per
consumer group, aggregating every tenant through `tenant_id = ANY(...)`; the predicates mirror
`SqlLockAndSelect` — the five rentable statuses, the group's lookback (from the start of the day) and
the batching window. For registered routes the probe also matches the message part and payload type.
A direct query for a group without a local route uses the group alone. Terminal tasks, and tasks older than the group's lookback (or than `MaxTaskAge`,
when it is set), are not backlog.

By default the probe reads committed data once a minute without locking rows. PostgreSQL takes
an ACCESS SHARE table lock. A 1 ms lock timeout limits waits behind conflicting DDL.
This timeout also covers built-in tenant discovery for metrics.

AutoDetect reads the first-level LIST bounds and checks for one visible message per tenant
through the parent table. Empty partitions contribute no tenants. Both delivery and metrics
fall back to `SELECT DISTINCT` for a DEFAULT child at the tenant level, unrecognized bounds,
or disabled partition pruning. Explicit tenant lists bypass discovery.

The rent query reads one tenant and stops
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
retention from the [table policy](Retention.md). `MaxTaskAge` is read once, when the provider's services are
resolved, and a non-positive one fails startup validation.

Manual replays bypass the group lookback. An explicit `MaxTaskAge` still limits both the age of the original message and the age of the replay task in these gauges.

## Original message expiry

PgRequeueResult counts created tasks and missing originals. No matching settled task gives two zeros. A successful exact lookup by tenant, branch, type, message ID and publication time with no matching active original means MessageExpired regardless of cause. Rental records 410 and one Delivery entry without invoking handlers. SQL errors and cancellation abort processing. Active leases and delays are respected. Deleted tasks cannot be updated. Already materialized payloads may still be delivered.

With default discovery the worker finds tenants through active tasks in configured groups.
This also covers tenants whose last message partition has been removed. An explicit tenant list
or a custom detector limits the sweep to the tenants it supplies.

A Generic Host worker checks up to 256 orphan tasks per configured tenant and group every 15 minutes, including older work outside the rental window. The batch limit bounds writes. Detection may scan historical leaves. Without a host, or for retired groups, invoke maintenance explicitly.

```csharp
int expired = await maintenance.ExpireMissingAsync(42, "orders", 256, ct);
```
