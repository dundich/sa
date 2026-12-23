# Requeue messages and monitor backlog

[← Sa.Outbox.PostgreSql](Readme.md) · [Русский](Recovery-ru.md)

## Requeue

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

## Backlog metrics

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
