# Tune caching, migration and cleanup

[← Sa.Partitional.PostgreSql](Readme.md) · [Русский](Maintenance-ru.md)

## Settings in Code — Full Reference

Below is every property of all three settings types, with comments and defaults.

### <a name="partcache"></a>PartitionCacheSettings — Partition Metadata Cache

Successful ensures are cached locally by qualified root, branch and period. A miss probes the requested path in the PostgreSQL catalogs.

| Property | Default | Description |
|----------|---------|-------------|
| `MaxEnsuredEntries` | `4096` | Maximum ensured keys per module. Oldest keys are evicted first. |
| [`CacheTtl`](#partcache) | `5 min` | How long a loaded snapshot stays usable. The deadline is checked on the read path, so the cache owns no timer. |

```csharp
.AddPartCache(b => b.Configure((_, opts) =>
{
    opts.CacheTtl = TimeSpan.FromMinutes(5);     // refresh every 5 minutes
}))
```

### <a name="migration"></a>PartitionMigrationSettings — Auto-Migration (Pre-Creation)

Background job that pre-creates future partitions so inserts are not blocked waiting for table creation.

| Property | Default | Description |
|----------|---------|-------------|
| [`ForwardDays`](#migration) | `2 days` | How many calendar days to pre-create on each tick, starting with today. Set to `3` to be safe that tomorrow's traffic finds no missing partition. Must be between 1 and 3660 (a typo there would ask for tens of thousands of tables). |
| [`AsBackgroundJob`](#migration) | `false` | Run as a hosted service (`true`) or only manually via [`IPartitionMigrationService`](Services.md#api-migration)? |
| [`MigrationJobName`](#migration) | `"Migration job"` | Job name in logs and the scheduler. When multiple modules exist, qualify it: `"Migration job [outbox]"`. |
| [`ExecutionInterval`](#migration) | `~4h ± jitter` | Interval between migration ticks. Jitter up to 59 minutes prevents thundering-herd when several instances restart simultaneously. |
| [`WaitMigrationTimeout`](#migration) | `3 sec` | How long to wait for the migration lock. If contended — the tick skips (returns `Busy`), the next tick tries again. Does not queue. |
| [`RunTimeout`](#migration) | `10 sec` | Time budget for a single run, counted from acquiring the lock. Should stay below `HostOptions.ShutdownTimeout` (30 s by default). DDL is idempotent, so an interrupted run is safely finished by the next tick. |

```csharp
.AddPartMigrationSchedule(b => b.Configure((_, opts) =>
{
    opts.ForwardDays = 3;                          // 3 days ahead
    opts.AsBackgroundJob = true;                   // run in background
    opts.MigrationJobName = "Migration job [outbox]";
    opts.ExecutionInterval = TimeSpan.FromHours(4);
    opts.WaitMigrationTimeout = TimeSpan.FromSeconds(3);
    opts.RunTimeout = TimeSpan.FromSeconds(10);
}))
```

### <a name="cleanup"></a>PartitionCleanupSettings

[DropAfter, ArchiveAfter, CleanAsync, PlanCleanupAsync, GetStatisticsAsync](Retention.md)

Configure retention per table. Without a policy data is retained indefinitely.
