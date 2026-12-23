# Tune caching, migration and cleanup

[← Sa.Partitional.PostgreSql](Readme.md) · [Русский](Maintenance-ru.md)

## Settings in Code — Full Reference

Below is every property of all three settings types, with comments and defaults.

### <a name="partcache"></a>PartitionCacheSettings — Partition Metadata Cache

In-memory cache so reads do not hit the cache table on every check.

| Property | Default | Description |
|----------|---------|-------------|
| [`CachedFromDate`](#partcache) | `1 day` | Look-back window of a reload: partitions whose range starts before `now − CachedFromDate` are dropped from the snapshot. Sufficient to still capture the partition currently being written to. |
| `MaxEnsuredEntries` | `4096` | Maximum ensured keys per module. Oldest keys are evicted first. |
| [`CacheTtl`](#partcache) | `5 min` | How long a loaded snapshot stays usable. The deadline is checked on the read path, so the cache owns no timer. |

```csharp
.AddPartCache(b => b.Configure((_, opts) =>
{
    opts.CachedFromDate = TimeSpan.FromDays(1);  // capture the current partition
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

### <a name="cleanup"></a>PartitionCleanupSettings — Auto-Cleanup

Background job that retires old partitions.

| Property | Default | Description |
|----------|---------|-------------|
| [`DropPartsAfterRetention`](#cleanup) | `30 days` | Age threshold after which a partition is retired. For event sourcing often 90–365 days; for outbox messages — 7–30 days. |
| [`CleanupMode`](#cleanup) | `Drop` | What to do with an expired partition: [`Drop`](#cleanup-mode-drop) — delete entirely, [`Archive`](#cleanup-mode-archive) — move into an archive schema. |
| [`ArchiveSchemaName`](#cleanup) | `"archive"` | Schema where partitions are moved when `CleanupMode = Archive`. Ignored in `Drop` mode. Tables keep their name — name collisions within the same schema cause errors. |
| [`ArchiveCollisionMode`](#cleanup) | `Fail` | What to do when the archive schema already holds that name: [`Fail`](#cleanup-mode-archive) leaves the live partition in place and logs the clash, `RenameExisting` moves the older archived copy to `{name}{sep}prev$N` and archives the new one under the canonical name. |
| [`PruneEmptyListParts`](#cleanup) | `false` | Also drop list-level partitions whose whole subtree holds no rows (and whose value is not declared by the migration). |
| [`AsBackgroundJob`](#cleanup) | `false` | Run as hosted service or only manually via [`IPartitionCleanupService`](Services.md#api-cleanup)? |
| [`ExecutionInterval`](#cleanup) | `~4h ± jitter` | Interval between cleanup ticks. |
| [`InitialDelay`](#cleanup) | `1 min` | Delay before the first run after application start. Allows migration and initial data population to complete. |

```csharp
.AddPartCleanupSchedule(b => b.Configure((_, opts) =>
{
    opts.DropPartsAfterRetention = TimeSpan.FromDays(7);
    opts.CleanupMode = PartCleanupMode.Drop;
    opts.ArchiveSchemaName = "archive";
    opts.AsBackgroundJob = true;
    opts.InitialDelay = TimeSpan.FromMinutes(1);
}))
```

#### <a name="cleanup-mode-drop"></a>CleanupMode = Drop

Standard behaviour — physically removes the partition via `DROP TABLE`. Data is permanently lost. Suitable for ephemeral data (outbox, audit, logs).

#### <a name="cleanup-mode-archive"></a>CleanupMode = Archive

Moves the partition to another schema (`ALTER TABLE ... SET SCHEMA "archive"`). The table is preserved but stops participating in queries against the main schema. The archive schema is created automatically (`CREATE SCHEMA IF NOT EXISTS`); a database role without `CREATE` on the database has to create it in advance.

Tables keep their name, so an archived copy and a later partition of the same window collide: if data is written into a window that was already archived, the leaf is re-created in the live schema (and becomes visible to cleanup again), and the second archive pass finds the name taken. With the default `ArchiveCollisionMode = Fail` the pass logs `EventId 410` and leaves the live partition in place (attached, or already detached by an interrupted run) instead of detaching it and failing on the name — rename or drop the stale archived copy by hand. With `ArchiveCollisionMode = RenameExisting` the library moves the older archived copy (and its indexes) to `{name}{separator}prev$1`, then `$2`, …, and archives the new partition under the canonical name, so a query against `archive."{name}"` always sees the most recent data (`EventId 411` records the rename).

#### Empty list partitions

Cleanup retires **range leaves** only; a tenant (or any other list value) that stopped being used keeps its intermediate `{table}{separator}{value}` partition and its `def$` child forever. `PruneEmptyListParts = true` additionally drops such a list-level partition when nothing in its subtree holds a row **and** its value is not declared by the table's migration support (so the next migration tick does not re-create it). A declared branch renamed by `WithLongPartitionName` is recognized through the callback and treated as declared. It is off by default: dropping a structural partition that a writer may target is a decision for the application.

## Behaviour Notes

- **UTC everywhere.** Partition names, range boundaries and cache windows are computed from the UTC calendar, so two hosts in different time zones create the same partition for the same instant.
- `EnsurePartsAsync` remembers up to `MaxEnsuredEntries` keys for `CacheTtl`, including backdated writes outside the snapshot window.
- **Retries and serialization.** Both the read and write path of the repository go through the retry strategy of `Sa.Data.PostgreSql`, so a transient database failure does not reach the caller. DDL is additionally serialized **per module** (one `IPartRepository` per module): inside a module two partitions are never created concurrently, while two modules that share one data source are not serialized against each other — their partition names never overlap, so the only shared object is the `CREATE SCHEMA IF NOT EXISTS` / cache DDL, which is idempotent. The adoption pass is the exception: it runs inside its own transaction under a PostgreSQL advisory lock and does **not** go through the retry strategy, a transient failure there fails that migration run.
- **Job error handling.** Only the expected stop (cancellation / timeout) is suppressed. A real failure of one table is logged (migration `EventId 104`, cleanup `EventId 207`) and the run continues with the remaining tables, so one broken table does not starve the others; the run as a whole then fails, is retried, and aborts *that* job — not the application.
- **Fill factor.** Applied to date-range children only. When `WithFillFactor` was never called the clause is omitted and PostgreSQL applies its own default (100).
- Migration logs distinguish lock contention, deadline expiry and database errors.
