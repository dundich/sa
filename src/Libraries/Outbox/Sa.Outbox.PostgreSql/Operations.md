# PostgreSQL Outbox operations

## Minimal configuration

```csharp
builder.Services.AddSaOutboxUsingPostgreSql("orders-outbox",
    pg => pg.FromConfiguration("Outbox"), configureOutbox: ConfigureOutbox);
builder.Services.AddSaOtel(otel => otel.FromConfiguration(builder.Configuration)
    .WithOutbox().WithPartitions());
```

```json
{
  "ConnectionStrings": { "Outbox": "Host=localhost;Database=orders;Username=worker" },
  "Outbox": { "ConnectionStringName": "Outbox" }
}
```

Supply secrets through the deployment configuration. The connection name defaults to the final component of the section path. Keep application message types, serialization, tenants and consumers in ConfigureOutbox. Sa.Otel is optional. Applications using another SDK can subscribe to the resolved ActivitySource and Meter through OutboxTelemetryNames.Resolve, PgOutboxMetrics.RetentionMeterName and PartitionTelemetry.MeterName.

## Full example

```json
{
  "ConnectionStrings": { "Outbox": "Host=localhost;Database=orders;Username=worker" },
  "Outbox": {
    "ConnectionStringName": "Outbox",
    "Postgres": {
      "Schema": "orders",
      "Tables": { "TaskQueue": { "FillFactor": 40 } },
      "Migration": { "AsBackgroundJob": true, "ForwardDays": 2 },
      "Cleanup": {
        "AsBackgroundJob": true,
        "MaxPartitionsPerRun": 20,
        "MaxBytesPerRun": 53687091200,
        "MaxRunDuration": "00:02:00"
      }
    },
    "Partitions": {
      "Message": { "Period": "Day", "PreCreate": 3, "DropAfter": "30.00:00:00", "RequireCompletedDeliveries": true },
      "TaskQueue": { "Period": "Day", "PreCreate": 3, "DropAfter": "30.00:00:00", "RequireCompletedTasks": true },
      "Delivery": { "Period": "Day", "PreCreate": 3, "DropAfter": "14.00:00:00" },
      "Error": { "Period": "Month", "PreCreate": 1, "ArchiveAfter": "90.00:00:00", "ToSchema": "archive" }
    },
    "Metrics": {
      "Profile": "Production",
      "CollectionMode": "SingleInstance",
      "Tags": { "Provider": true, "ConsumerGroup": true, "TenantId": false, "Part": true, "Outcome": true, "Operation": true },
      "Publication": { "Enabled": true },
      "Delivery": { "Enabled": true },
      "Database": { "Enabled": true },
      "Backlog": { "Enabled": true, "RefreshInterval": "00:00:30" },
      "Cursors": {
        "IncludeTenantId": true,
        "RefreshInterval": "00:01:00",
        "IncludeMessageCount": false,
        "IncludeTaskCount": true,
        "IncludeLagAge": true
      },
      "Partitions": { "Enabled": true, "RefreshInterval": "00:15:00" }
    },
    "Telemetry": {
      "ApplicationName": "Orders",
      "SourceName": "Orders.Outbox.Trace",
      "MeterName": "Orders.Outbox.Metrics",
      "Enabled": true,
      "AutoStartConsumerSpan": true,
      "PropagateWithoutListener": false
    }
  },
  "Otel": {
    "ServiceName": "Orders",
    "OtlpEndpoint": "http://localhost:4317",
    "TraceSampleRatio": 0.1,
    "MetricExportInterval": "00:00:30"
  }
}
```

FromConfiguration accepts a nested path. Settings actions run in registration order. A profile is applied before its explicit keys. Later fluent changes win for scalar settings. Choose a single source per table for expiration. Multiple retention policies are rejected. The last explicit data source action supplies the connection. Each provider has its own tables, schedules, metrics and query services. Telemetry names and activity flags are shared by the process's DI container. Declare Telemetry once or supply identical settings across sections and AddOutboxTelemetry. Conflicting explicit configurations throw. The newer Sa.Otel integration discovers actual names through DI. Export cadence and SQL sampling intervals are independent.

## Partition policies

New task partitions default to `fillfactor=40` to leave space for HOT updates during lease acquisition and ACK. Existing partitions retain their storage settings. If pending tasks dominate disk use, consider a higher value. A partition override takes precedence over the table setting. See [table defaults](Configuration/Tables.md#tables).

```csharp
pg.WithPartitions(p =>
{
    p.Message.ByDay().PreCreate(3).DropAfter(TimeSpan.FromDays(30)).RequireCompletedDeliveries();
    p.TaskQueue.ByDay().PreCreate(3).WithFillFactor(40).WithAutovacuum(0.05m, 0.02m)
        .DropAfter(TimeSpan.FromDays(30)).RequireCompletedTasks();
    p.Delivery.ByDay().PreCreate(3).DropAfter(TimeSpan.FromDays(14));
    p.Error.ByMonth().PreCreate(1).ArchiveAfter(TimeSpan.FromDays(90)).ToSchema("archive");
});
```

**Expiration alone can discard unprocessed messages and unfinished tasks.** Without DropAfter or ArchiveAfter storage is permanent. No completion checks are implicit. Select each guard separately for DROP and ARCHIVE. Replace legacy global expiration with individual policies when upgrading. Changing a live tree's period requires migration. Message, TaskQueue and Delivery retain the tenant and part/group LIST hierarchy. Error has only RANGE. Offset and Type are untouched. PreCreate adds future periods after the current UTC period. Leave it unset to inherit ForwardDays. Use ForActiveBranches with an application activity snapshot to avoid preparing future periods on cold branches.

All three cleanup budgets default to null. Set strictly positive values. Drops and archives share count and physical byte budgets. A too-large leaf is skipped, including the first one. MaxRunDuration stops new work. Read the result and partial-report contract in [partition maintenance](../../Misc/Sa.Partitional.PostgreSql/Retention.md).

Message protection checks matching registered groups, publication sequence, group offsets, explicit completion evidence and unfinished tasks across all task dates. Run cleanup in a process with the complete subscription catalog. A paused or late group can prevent retirement. A missing route, missing evidence, unexpected status, task outside the lookback window or uncertain lock cannot establish completion. Offset advancement alone is insufficient. With protected messages, keep TaskQueue indefinitely or set its retention at least as long as Message. Cleanup visits Message first and defers any task partition with primary tasks referencing active messages, including targeted cleanup. Delivery history may expire independently. Requeue and publication must use the same PostgreSQL relations. Message retirement proves coverage before taking the final locks. See [the closing protocol](Retention.md). A dry run performs no writes. No message counters are updated on the hot path. See [measurements and query plans](Retention-benchmark.md).

## Cursors

```csharp
var cursors = provider.GetRequiredKeyedService<IOutboxCursorManager>("orders-outbox");
var cursor = await cursors.GetAsync(42, "shipping", ct);
var query = new OutboxCursorQuery
{
    TenantId = 42, IncludeMessageCount = true, IncludeTaskCount = true,
    IncludeLagAge = true, IncludeSequenceBounds = true
};
await foreach (var item in cursors.EnumerateAsync(query, ct))
    Console.WriteLine($"{item.ConsumerGroup} {item.Offset} {item.PendingMessageCount} {item.FirstAvailableSequence}..{item.LastAvailableSequence}");
```

Default queries read only existing offsets. Missing rows return null. Diagnostics never create or advance offsets. A loader offset tracks task formation. PendingMessageCount counts matching messages above it, including future scheduled work in the loader window. PendingTaskCount includes postponed, processing, retry and warning tasks. Unrequested values and ages of empty sets are null. Bounds refer to currently accessible messages. Exact counts and ages can scan large tables.

## Metrics

```csharp
pg.WithMetrics(MetricsProfile.Production, m =>
{
    m.Tags.TenantId = false;
    m.Cursors.IncludeTenantId = true;
    m.Backlog.IncludeTenantId = true;
    m.CollectionMode = MetricsCollectionMode.SingleInstance;
});
```

By default, backlog and offset-only cursor samples refresh once a minute. Partition inventory is off.
Minimal disables SQL samples. Production adds task counts and ages every five minutes and partition
inventory every 15 minutes. Diagnostics samples backlog every 30 seconds, enables tenants and exact
message counts, and samples cursors and partitions every five minutes. These intervals are minimums.
The built-in backlog, task and cursor metric queries use committed snapshots and a 1 ms lock timeout.
Conflicting DDL can cause a failed sample. Storage writes and interactive cursor queries keep their own settings.
For queues retaining many completed tasks, consider enabling `TaskQueue.CreateRentIndex` during a maintenance window.

IncludeTenantId aliases Tags.TenantId. Nullable per-probe overrides take precedence. Counts sum across omitted dimensions, ages and alerts take the maximum. Offset is suppressed unless provider, group and tenant identify a single cursor. Per-tenant backlog uses one grouped query per consumer group.

PerInstance samples each replica. Disabled leaves local events active. SingleInstance elects a sampler per provider key and qualified message table in a PostgreSQL database. It needs one extra unpooled session and session-affine PostgreSQL connections. Followers retry a nonblocking advisory lock after five seconds. The holder checks the session between refreshes and closes it on shutdown, failure or loss of listeners. Sample callbacks read memory only. Failover is eventual. Plan for a gap until PostgreSQL notices a dead session. Use consistent subscriptions on all replicas.

* outbox.publish.duration and errors cover a publish call. outbox.store.duration, errors, batch.size and bytes cover chunks and known serialized payload bytes. Retries can measure more than committed rows.
* outbox.deliver.duration covers a pass, handler.duration covers the courier, inflight counts messages in the courier, attempts records the attempt number. end_to_end.duration is measured after fully confirmed successful batches. Partial confirmation has no per-message mapping. lease_lost tracks renewal failures matching no rows.
* outbox.pg.operation.duration distinguishes copy, poll, load, rent, lock and confirm. outbox.backlog.messages measures rentable work. outbox.cursor.lag.messages counts available unpublished-to-task work. outbox.task.active separates pending, processing, retry, postponed and warn. Ages and durations use seconds except outbox.retention.duration (ms). Timestamps use Unix seconds.
* Probe duration, errors, last_success and sample.age describe refresh cost and freshness. A missing series can mean no observation or a failed probe. Partition inventory reads catalogs and reevaluates guards. Enable it at a low cadence.

## Recording loss at retirement

```csharp
pg.WithPartitions(p =>
{
    p.Message.ByDay().DropAfter(TimeSpan.FromDays(60)).TrackLosses();
    p.TaskQueue.ByDay().DropAfter(TimeSpan.FromDays(30)).TrackLosses();
    p.Lost.ByMonth().PreCreate(1).DropAfter(TimeSpan.FromDays(90));
});

var losses = provider.GetRequiredKeyedService<IOutboxLossReader>(scopeKey);
await foreach (var loss in losses.EnumerateAsync(new OutboxLossQuery(TenantId: 42), ct))
    Console.WriteLine($"{loss.Source} {loss.ConsumerGroup} {loss.Reason} {loss.LostCount}");
```

```json
{
  "Outbox": {
    "Partitions": {
      "Message": { "Period": "Day", "DropAfter": "60.00:00:00", "TrackLosses": true },
      "TaskQueue": { "Period": "Day", "DropAfter": "30.00:00:00", "TrackLosses": true },
      "Lost": { "Period": "Month", "PreCreate": 1, "DropAfter": "90.00:00:00" }
    }
  }
}
```

Both switches default to false. The keyed journal defaults to `outbox_lost` and supports `Partitions.LostTableName`. It partitions by detection time. Without explicit retention it remains indefinitely. Use `CleanAsync("outbox_lost", ct)` to retire whole expired periods under the same budgets. No recursive tracking occurs.

Counts cover observed deliveries, grouped by source period [start,end), tenant, group, part, type and reason. Active tasks whose originals still exist count once on the first retirement of either side (`task_removed`, `message_removed`, or `replay_removed` for manual repeats). The loader advances its offset atomically with task creation. Matching messages above an existing offset and within subscription floors count as `not_created`, or `outside_lookback` before the current lookback window. Missing cursors and missing task history below the offset are inconclusive and excluded. These summaries are a lower bound when evidence is incomplete. They cannot reconstruct manual deletions.

The scan takes a shared lock on the retiring leaf and coordinates with loaders before the exclusive DDL lock. Old work can wait or cause a retry. The journal and retirement commit together. Plans, vetoes and rollbacks produce no rows. Tracking adds no queries to publication or delivery. Strict guards remain separate.

### Initialize 0.23

Use a [fresh Outbox schema](Upgrading.md) for 0.23. The provider creates tables and prepares partitions without converting 0.22 data. Initialize every root before enabling cleanup.

Query active bounds with `IncludeSequenceBounds`. Only candidate Message leaves acquire the invalidation trigger. A late write sets the dirty flag even if the snapshot was missing, and saving proof never clears it. Retirement needs no history for MessageExpired. See [recovery](Recovery.md).

### Subscription catalog

With either strict switch or either loss switch, migrate Message before running cleanup, including during rollout. Each provider registers the union of its known routes for its Message root OID. Conflicting catalogs block protected retirement and tracking. Review obsolete subscriptions manually after draining previous versions. A basic replica never registers routes and cannot be discovered by this protocol. Ensure all replicas that share a root use the same complete subscription configuration before enabling cleanup. Disabling features leaves shared catalog data intact.
