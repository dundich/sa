# Pg Outbox retention

[← Sa.Outbox.PostgreSql](Readme.md) · [Русский](Retention-ru.md)

Add `Partitions` under `Outbox` in the [DI example](QuickConfig.md). Keep background cleanup disabled for the first run.

```json
{
  "Partitions": {
    "Message": {
      "Period": "Day", "PreCreate": 3,
      "DropAfter": "30.00:00:00", "RequireCompletedDeliveries": true
    },
    "TaskQueue": {
      "Period": "Day", "PreCreate": 3,
      "DropAfter": "30.00:00:00", "RequireCompletedTasks": true
    },
    "Delivery": { "Period": "Day", "PreCreate": 3, "DropAfter": "14.00:00:00" },
    "Error": {
      "Period": "Month", "PreCreate": 1,
      "ArchiveAfter": "90.00:00:00", "ToSchema": "archive"
    }
  }
}
```

`PreCreate` adds future periods to the current one. The provider derives branches from tenants, message partitions and groups. `Type` and `Offset` remain ordinary tables. Omit both `DropAfter` and `ArchiveAfter` for indefinite storage.

> **Data loss risk.** Both guards are opt-in. Without them a partition can leave the live schema with unread messages or active tasks. A task needs its original `Message`. Protecting just the queue cannot guarantee this.

## Preview first

```csharp
using Microsoft.Extensions.DependencyInjection;
using Sa.Partitional.PostgreSql;

var manager = host.Services.GetRequiredKeyedService<IPartitionManager>("orders");
await foreach (var item in manager.PlanCleanupAsync(ct))
    Console.WriteLine($"{item.Table} {item.Partition} {item.Action} {item.Reason}");
```

After review set `Outbox:Postgres:Cleanup:AsBackgroundJob` to `true`. The same section accepts `ExecutionInterval`, `MaxPartitionsPerRun`, `MaxBytesPerRun` and `MaxRunDuration`. See [limits and reporting](../../Misc/Sa.Partitional.PostgreSql/Cleanup.md).

[Guard costs on a million messages](Retention-benchmark.md).

## Closing a protected Message period

Run schema migrations on all participants before enabling cleanup. When protection or loss tracking is enabled, migrations persist subscriptions in `__sa_outbox_routes`. Cleanup expects the complete catalog. Retired subscriptions require explicit reconciliation after draining their work. A subscriber that has never been registered in this database cannot be inferred. Changing the period or restoring the database requires rechecking partition metadata and OIDs.

With RequireCompletedDeliveries, TaskQueue must be retained indefinitely or at least as long as Message. The module visits Message first. Even without RequireCompletedTasks, DROP and ARCHIVE of a task partition wait while any primary task references a live message. This covers different period sizes, blocked messages and targeted cleanup. Plans show current dependencies (message_still_active) without simulating earlier removals. Each snapshot stores per-type maximum sequences in its marks JSONB column.

For upgrades stop old workers first. Old snapshots without marks require fresh verification. Restore any already retired primary tasks for protected active messages before upgrading or their missing evidence will block cleanup. Legacy receipts and marks tables are no longer used. Remove them manually only after verifying all providers sharing the schema.

1. Arm the candidate message leaf with a change trigger. A late publication invalidates that leaf's proof. Migrations remove the former library TaskQueue gate. There is no trigger, additional active index or extra SQL command on fresh tasks.
2. Scan all task dates for unfinished primary work. Verify the complete set of primary deliveries, routes and offsets outside the final lock. Retry, Postpone and Processing prevent retirement. Primary tasks (`parent_task_id IS NULL`) can never be reactivated after success. Manual replays (`parent_task_id IS NOT NULL`) do not participate in this proof.
3. Every preflight checks unfinished primary tasks before trusting cached evidence. The DDL transaction rechecks and locks primary rows of that tenant, branch and original period using FOR SHARE NOWAIT. A committed retry blocks retirement. An existing writer causes a skip. A later update to a protected row waits until transaction completion. These row locks can generate WAL and scan multiple partitions. They last through COMMIT. The exclusive Message leaf lock starts only afterwards.
4. Lock and verify the leaf. Recheck the proof, routes and offsets while holding the same transaction advisory locks as the primary loader for each tenant and group. Busy locks and invalid proofs defer cleanup. Retirement writes no message or cursor history. The final phase never rescans TaskQueue. Do not rewind offsets, update task state directly or mix old and new workers. Drain old versions before enabling cleanup.

Only use the provider's normal transactional paths. Direct SQL, disabled triggers, rewriting history, arbitrary clocks or a replica running the old schema violate the assumptions. The trusted TimeProvider assigns publication and task dates. Keep business timestamps in payloads. A replay creates a new task today and may load an older live message. See [recovery](Recovery.md).


## Legacy index migration

The library no longer creates ix_…_unfinished. Old indexes have no library ownership marker. Migration never drops an object based on its name. Substitute the qualified TaskQueue parent below.

```sql
SELECT i.indexrelid::regclass, pg_get_indexdef(i.indexrelid),
       pg_get_expr(i.indpred, i.indrelid) AS predicate
FROM pg_index i
WHERE i.indrelid = 'orders.task_queue'::regclass AND i.indpred IS NOT NULL;
```

Compare against the deployment history. The old guard predicate tested status, delivery_id and msg_seq. Only after verifying provenance, retire that qualified parent index with DROP INDEX during maintenance. Preserve the rent index and user indexes. Until removed, the obsolete index still costs writes.

## Loss summaries

```csharp
pg.WithPartitions(p =>
{
    p.Message.ByDay().ArchiveAfter(TimeSpan.FromDays(30)).ToSchema("cold").TrackLosses();
    p.TaskQueue.ByDay().DropAfter(TimeSpan.FromDays(14)).TrackLosses();
    p.Lost.ByMonth().PreCreate(1).DropAfter(TimeSpan.FromDays(90));
});

var reader = provider.GetRequiredKeyedService<IOutboxLossReader>(scopeKey);
await foreach (var loss in reader.EnumerateAsync(new OutboxLossQuery(TenantId: 42, From: start), ct))
    Console.WriteLine((loss.ConsumerGroup, loss.Source, loss.Reason, loss.LostCount));
```

```json
{
  "Outbox": {
    "Partitions": {
      "LostTableName": "outbox_lost",
      "Message": { "Period": "Day", "ArchiveAfter": "30.00:00:00", "ToSchema": "cold", "TrackLosses": true },
      "TaskQueue": { "Period": "Day", "DropAfter": "14.00:00:00", "TrackLosses": true },
      "Lost": { "Period": "Month", "PreCreate": 1, "DropAfter": "90.00:00:00" }
    }
  }
}
```

Both switches default to off. Example durations are illustrative. No DropAfter means unlimited log retention. The default name is the queue name plus _lost. UTC detected_at determines the log partition. Background, general and targeted manager.CleanAsync("outbox_lost", ct) retire whole expired leaves subject to shared cleanup limits. The log does not track itself.

Rows group by tenant, group, branch, type registry ID, half-open source period, table and reason. From and Until select detection seconds in UTC, excluding Until. Counts are deliveries, without payloads.

* not_created and outside_lookback count matching subscriptions above a known group cursor after applying the date floor. The latter is outside the current loader window at detection. Missing cursors and unknown registrations are excluded. Gaps below the offset do not count because completed tasks may have been retired.
* message_removed and task_removed count Pending, Processing, Retry, Postpone and Warn primary tasks while both sides exist. replay_removed is the corresponding manual replay. Only the first retirement counts. Missing observations from disabled sources are not reconstructed.

Aggregation runs in the DDL transaction before the exclusive leaf lock. It locks the retiring leaf, relevant work and, for Message, group loading and manual requeue. These operations can be delayed by a scan. Use consistent settings and a complete subscription catalog across maintenance replicas. Conflict, denial or rollback leaves no summaries. An empty prepared log leaf can remain. Planning never writes. Ordinary writes and delivery never query the log.
