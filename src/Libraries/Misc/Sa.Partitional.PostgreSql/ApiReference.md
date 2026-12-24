# API Reference

## Architecture Diagram

```
┌──────────────────────────────────────────────────────┐
│  AddSaPartitional(configure)                          │
│  AddSaPartitional(key, configure)   ← keyed module    │
│                                                      │
│  ┌─────────────┐  ┌──────────────┐  ┌────────────┐ │
│  │ Table Builder│  │ Part Cache   │  │ Migration  │ │
│  │ (ISettings) │  │ (PartCache)  │  │ Schedule   │ │
│  └──────┬──────┘  └──────┬───────┘  └─────┬──────┘ │
│         │                 │                │        │
│  ┌──────▼────────────────▼────────────────▼──────┐ │
│  │           IPartitionManager                   │ │
│  │   • MigrateAsync()                            │ │
│  │   • EnsurePartsAsync()                         │ │
│  └───────────────────────────────────────────────┘ │
└──────────────────────────────────────────────────────┘
         │              │               │
         ▼              ▼               ▼
  ┌───────────┐ ┌────────────┐ ┌──────────────┐
  │ Repository│ │ SQL Builder│ │ Cleanup Job  │
  │ (DDL exec)│ │ (template) │ │ (DROP parts) │
  └───────────┘ └────────────┘ └──────────────┘
```

## Upgrading from 0.21

| Previous contract | 0.22 contract |
|---|---|
| `IPartConfiguration` | `IPartitionBuilder` |
| `ISettingsBuilder` | `IPartitionSettingsBuilder` |
| `IMigrationService` / `IPartCleanupService` | `IPartitionMigrationService` / `IPartitionCleanupService` |
| `PartCacheSettings` | `PartitionCacheSettings` |
| `MigrationScheduleSettings` / `PartCleanupScheduleSettings` | `PartitionMigrationSettings` / `PartitionCleanupSettings` |
| `MigrationJobConstance` | `PartitionJobDefaults` |
| `GetPartsFromDate` / `GetPartsToDate` | `GetPartsFromDateAsync` / `GetPartsToDateAsync` |
| Integer migration result on the manager and migration service | Check `PartitionMigrationResult.Status` before using `ExecutedBatches`. The low-level repository still returns an integer. |

## LIST-only tables

Use `.PartByList("tenant_id").WithoutRange()` for a terminal LIST leaf. The primary key contains
the ID and LIST columns. `ITableSettings.ListOnly` is true and `PartByRangeFieldName` is empty.
Date-based cleanup skips this table in every mode. A mixed module can keep the existing migration
and cleanup services. Range metadata queries report no periods for a LIST-only table.

## Registration

Register each module once. Calling `AddSaPartitional` twice for the same key or configuring a missing module throws `InvalidOperationException`.

```csharp
services.AddSaPartitional(pg => pg.WithConnectionString(connectionString));
services.ConfigureSaPartitional(pg => pg.WithCache(c => c.MaxEnsuredEntries = 2048));

services.AddSaPartitional("sales", pg => pg
    .WithMigration(m => m.ForwardDays = 3)
    .WithCleanup(c => c.DropPartsAfterRetention = TimeSpan.FromDays(30))
    .WithTables((_, tables) => tables.AddSchema(schema =>
        schema.AddTable("orders", "id bigint NOT NULL").PartByRange(PgPartBy.Day))));
services.ConfigureSaPartitional("sales", pg => pg.WithMigration(m => m.AsBackgroundJob = true));
```

The two-argument table callback `(sp, tables) => …` remains available with or without a key.
Its additional `bool? asBackgroundJob` overload controls both jobs together.

| Aspect | Keyless | Keyed |
|---|---|---|
| Services | unkeyed | keyed under `key`: `IPartitionManager`, `IPartRepository`, `IPartitionMigrationService`, `IPartitionCleanupService`, `IPartitionSettingsBuilder`, `ISqlBuilder`, `IPartCache`, settings |
| Schedule | default (unkeyed) schedule | named schedule `key` (`sp.GetRequiredKeyedService<IScheduler>(key)`) |
| Job ids / names | fixed | derived from `key` (`Migration job [key]`, `Cleanup job [key]`) |
| Data source | always registers the default one; `.AddDataSource(cfg)` configures it | keyed `IPgDataSource`, keyed `NpgsqlDataSource`, then shared sources in that order |
| Extend a registration | `ConfigureSaPartitional(configure)` | `ConfigureSaPartitional(key, configure)` |
| `AddDataSource()` without a callback | registers the default source and repository | registers the repository without creating a named source |

`key` must be non-empty and must not be `Sa.Schedule.Setup.DefaultName` (`"default"`), otherwise
`AddSaPartitional` throws `ArgumentException`.

## Settings Configuration

`IPartitionBuilder` exposes one method per scalar settings type; each takes a builder callback:

```csharp
public interface IPartitionBuilder
{
    IPartitionBuilder AddPartCache(
        Action<IPartSettingsBuilder<PartitionCacheSettings>>? configure = null);

    IPartitionBuilder AddPartMigrationSchedule(
        Action<IPartSettingsBuilder<PartitionMigrationSettings>>? configure = null);

    IPartitionBuilder AddPartCleanupSchedule(
        Action<IPartSettingsBuilder<PartitionCleanupSettings>>? configure = null);
}

public interface IPartSettingsBuilder<TSettings> where TSettings : class
{
    IPartSettingsBuilder<TSettings> FromConfiguration(string sectionPath);
    IPartSettingsBuilder<TSettings> Configure(Action<IServiceProvider, TSettings> configure);
    IPartSettingsBuilder<TSettings> Options(Action<OptionsBuilder<TSettings>> configureSettings);
}
```

The settings are standard **named options** — one instance per module: the module key for a keyed
module, the unnamed instance (`Options.DefaultName`) for the keyless one. The pipeline order is
**section → code → `Options(...)` actions → validation**, fixed regardless of where the calls sit in
the fluent chain. Validation is fail-fast through an `IValidateOptions<T>` validator registered
together with `ValidateOnStart()`, so an invalid section or code value surfaces as an
`OptionsValidationException` at host start and on the first read.

## Adoption of an Existing Table

`ISchemaBuilder` exposes one extra method next to `AddTable`:

```csharp
public interface ISchemaBuilder
{
    ITableBuilder CreateTable(string tableName);
    ITableBuilder AddTable(string tableName, params string[] sqlFields);

    /// <summary>
    /// Existing ordinary table: converted into a partitioned one on the first migration and then
    /// managed by the library. The column set must match the live table exactly.
    /// </summary>
    ITableBuilder AdoptTable(string tableName, params string[] sqlFields);
}
```

`ITableSettings.RootMode` reports the mode (`Create` or `Adopt`). The conversion is performed by
`PartTableAdopter` the first time the table is touched by `MigrateAsync` or `EnsurePartsAsync`:

| Observed state | Action |
|---|---|
| ordinary table (`relkind='r'`) | rename to `{table}__backup$`, create the partitioned root, create partitions for the existing rows, copy them, advance the identity sequence, verify the row counts, commit |
| partitioned table **with** the library's cache table | already adopted: verify the declared columns, skip the conversion |
| partitioned table **without** the cache table | rejected — the library does not take over somebody else's partitions |
| missing table | rejected |

The conversion holds a transaction-scoped advisory lock, so concurrent hosts convert once. Incoming
foreign keys and dependent views abort the conversion; indexes and triggers stay on the backup. The
original table is kept as the backup after a successful run; `.WithConversionBackup(ConversionBackupMode.Drop)`
drops it inside the transaction after the row-count check.

## Range Key Types

`ITableSettings.RangeKeyType` is detected from the declared range column and controls how bounds are
emitted:

| Column declaration | Range key | Bounds |
|---|---|---|
| `bigint` / `int8` | `UnixSeconds` | `FOR VALUES FROM (1793001600) TO (1793088000)` |
| `timestamptz` / `timestamp with time zone` | `TimestampTz` | `FROM ('2026-10-29 00:00:00+00') TO (...)` |
| `timestamp` / `timestamp without time zone` | `Timestamp` (UTC) | `FROM ('2026-10-29 00:00:00') TO (...)` |
| `date` | `Date` | `FROM ('2026-10-29') TO ('2026-10-30')` |

The cache table keeps `from_date`/`to_date` as Unix seconds in every mode, so cleanup and the
`DateTimeOffset` API are identical. `.WithRangeKey(RangeKeyType...)` overrides the detected type for
a column declared through a domain or an alias; `time`, `integer` and `numeric` are rejected.

## Long Partition Names

A regular partition name that exceeds PostgreSQL's 63-byte limit is an error by default. To supply a
replacement, use `WithLongPartitionName`; the callback runs **only on overflow** and receives a
`PartitionNameContext` (`RootTableName`, `Separator`, `Values`, `RangeSuffix`, `IsDefaultPartition`,
`IdealName`, `IdealBytes`):

```csharp
.WithLongPartitionName(ctx =>
    $"{ctx.RootTableName}__h${Hash(ctx.IdealName)}"
    + (ctx.RangeSuffix is null ? string.Empty : $"__{ctx.RangeSuffix}"));
```

It must be deterministic, return a bare name of at most 63 UTF-8 bytes, and own uniqueness; the
library validates the length. It is called for intermediate list levels and `DEFAULT` partitions too.
The cache-table name is controlled by `WithPartTablePostfix`; the root name itself cannot be replaced.

## Key Interfaces

### `IPartitionManager`

Entry point for programmatic partition management. Registered as singleton via DI.

```csharp
public interface IPartitionManager
{
    /// <summary>Create any missing partitions across all configured tables.</summary>
    Task<PartitionMigrationResult> MigrateAsync();
    Task<PartitionMigrationResult> MigrateAsync(CancellationToken cancellationToken);

    /// <summary>Ensure a branch configured with PartByList(...).WithoutRange().</summary>
    Task EnsureListAsync(string tableName, StrOrNum[] partValues, CancellationToken cancellationToken = default);

    /// <summary>Use the specified dates for RANGE. LIST-only branches are ensured once.</summary>
    Task<PartitionMigrationResult> MigrateAsync(DateTimeOffset[] dates, CancellationToken cancellationToken = default);

    /// <summary>
    /// Ensure a specific partition exists; create it if absent.
    /// Checks the in-memory cache first, falls back to direct DDL if needed.
    /// Completes when the partition exists; failures surface as exceptions, so there is no result
    /// to inspect (a cache miss is not a failure).
    /// </summary>
    Task EnsurePartsAsync(
        string tableName,
        DateTimeOffset periodStart,
        StrOrNum[] partValues,
        CancellationToken cancellationToken = default);
    Task<bool> WaitMigrationAsync(TimeSpan timeout, CancellationToken ct = default);
    Task<int> CleanAsync();
    Task<int> CleanAsync(CancellationToken ct);
    Task<int> CleanAsync(DateTimeOffset toDate, CancellationToken ct = default);
}
```

A window migration returns `Busy` when the lock wait expires. Explicit dates wait for the lock until cancellation.
`Completed` reports the number of idempotent DDL batches in `ExecutedBatches`. On `TimedOut` some batches may already have committed.
Caller cancellation throws `OperationCanceledException` during both waiting and execution.

**Usage:**

```csharp
public class MyService
{
    private readonly IPartitionManager _parts;

    public MyService(IPartitionManager parts) => _parts = parts;

    public async Task OnDataReceived(string tenant, DateTimeOffset now)
    {
        // Ensures partition for this tenant/date exists before writing data
        await _parts.EnsurePartsAsync("events", now, new StrOrNum[] { tenant });
    }
}
```

### `IPartRepository`

Low-level DDL executor — creates, queries, drops and archives partitions directly against PostgreSQL.

```csharp
public interface IPartRepository
{
    /// <summary>Creates a single partition (child table) for the given table, date, and values.</summary>
    Task<int> CreatePartAsync(
        string tableName, DateTimeOffset periodStart, StrOrNum[] partValues,
        CancellationToken cancellationToken = default);

    /// <summary>Ensures all tables have partitions covering each date in <paramref name="dates"/>.</summary>
    Task<int> MigrateAsync(DateTimeOffset[] dates, CancellationToken cancellationToken = default);

    /// <summary>Same as above, but resolves list-partition values via <paramref name="resolve"/>.</summary>
    Task<int> MigrateAsync(
        DateTimeOffset[] dates,
        Func<string, Task<StrOrNum[][]>> resolve,
        CancellationToken cancellationToken = default);

    /// <summary>Retrieves all range partitions starting from <paramref name="fromDate"/>.</summary>
    Task<List<PartByRangeInfo>> GetPartsFromDateAsync(
        string tableName, DateTimeOffset fromDate,
        CancellationToken cancellationToken = default);

    /// <summary>Retrieves all range partitions up to and including <paramref name="toDate"/>.</summary>
    Task<List<PartByRangeInfo>> GetPartsToDateAsync(
        string tableName, DateTimeOffset toDate,
        CancellationToken cancellationToken = default);

    /// <summary>Drops all partitions whose exclusive range end ≤ <paramref name="toDate"/>.</summary>
    Task<int> DropPartsToDateAsync(
        string tableName, DateTimeOffset toDate,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Detaches every partition whose exclusive range end ≤ <paramref name="toDate"/> and moves it, under the
    /// same name, into <paramref name="archiveSchemaName"/> (created when missing). Its cache row is
    /// marked archived instead of being deleted, so a repeated run is a no-op. PostgreSQL 13+.
    /// A name the archive already holds is left in place and logged.
    /// </summary>
    Task<int> ArchivePartsToDateAsync(
        string tableName, DateTimeOffset toDate, string archiveSchemaName,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Same as above, but chooses the name-collision policy: <see cref="ArchiveCollisionMode.Fail"/>
    /// (leave in place, log) or <see cref="ArchiveCollisionMode.RenameExisting"/> (move the older
    /// archived copy and its indexes to {name}{sep}prev$N, then archive the new one).
    /// </summary>
    Task<int> ArchivePartsToDateAsync(
        string tableName, DateTimeOffset toDate, string archiveSchemaName,
        ArchiveCollisionMode collisionMode,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Drops list-level partitions whose whole subtree is empty and whose value the table's migration
    /// support does not declare. Opt-in via PartitionCleanupSettings.PruneEmptyListParts.
    /// A branch renamed by WithLongPartitionName is recognised and left alone.
    /// </summary>
    Task<int> PruneEmptyListPartsAsync(
        string tableName, CancellationToken cancellationToken = default);
}
```

### `IPartitionMigrationService`

Automated pre-creation of future partitions. Runs on schedule or manually.

```csharp
public interface IPartitionMigrationService
{
    /// <summary>Triggered after a successful migration cycle completes (one-shot).</summary>
    CancellationToken OnMigrated { get; }

    /// <summary>Migrates all tables for the configured forward-days window.</summary>
    Task<PartitionMigrationResult> MigrateAsync();
    Task<PartitionMigrationResult> MigrateAsync(CancellationToken cancellationToken);

    /// <summary>Migrates only for the specified dates.</summary>
    Task<PartitionMigrationResult> MigrateAsync(DateTimeOffset[] dates, CancellationToken cancellationToken = default);

    /// <summary>
    /// Waits asynchronously (up to <paramref name="timeout"/>) for an in-flight migration to
    /// complete. Returns <c>true</c> immediately when a migration has already completed - the signal
    /// is one-shot, so it answers "has a migration ever completed". Timeout returns false. Cancellation throws.
    /// </summary>
    Task<bool> WaitMigrationAsync(TimeSpan timeout, CancellationToken cancellationToken = default);
}
```

`OnMigrated` stays usable after the service is disposed (the underlying source is deliberately not
disposed), so a waiter that is still around during shutdown gets `false` instead of
`ObjectDisposedException`.

### `IPartitionCleanupService`

Automatic removal of old partitions past the retention window.

```csharp
public interface IPartitionCleanupService
{
    /// <summary>Drops partitions older than the configured retention period.</summary>
    Task<int> CleanAsync(CancellationToken cancellationToken);

    /// <summary>Drops all partitions with exclusive range end ≤ <paramref name="toDate"/>.</summary>
    Task<int> CleanAsync(DateTimeOffset toDate, CancellationToken cancellationToken);
}
```

`CleanAsync` follows `PartitionCleanupSettings.CleanupMode`: `Drop` deletes the partitions,
`Archive` detaches them and moves them into `PartitionCleanupSettings.ArchiveSchemaName` (see
`IPartRepository.ArchivePartsToDateAsync`). Manual and scheduled maintenance invalidate the local cache even after partial changes. Other processes can retain old entries for up to `CacheTtl`.

## Internal Components

| Component | File | Role |
|---|---|---|
| `PartitionManager` | `PartitionManager.cs` | Orchestrates cache, cleanup and migration for `IPartitionManager` |
| `PartCache` | `Cache/PartCache.cs` | In-memory cache of partition metadata per table |
| `PartMigrationService` | `Migration/PartMigrationService.cs` | Scheduled migration executor with dedup guard |
| `PartCleanupService` | `Cleaning/PartCleanupService.cs` | Drops old partitions based on retention settings |
| `MigrationJob` | `Migration/MigrationJob.cs` | `IJob` wrapper for scheduled migrations |
| `PartCleanupJob` | `Cleaning/PartCleanupJob.cs` | `IJob` wrapper for scheduled cleanup |
| `SqlBuilder` | `SqlBuilder/SqlBuilder.cs` | Generates DDL templates from `ITableSettings` |
| `PartRepository` | `Repositories/PartRepository.cs` | Executes DDL via Npgsql |
| `PartTableAdopter` | `Repositories/PartTableAdopter.cs` | Converts an adopted plain table into a partitioned one (once, transactionally) |
| `JobKeys` | `JobKeys.cs` | Deterministic per-key job ids/names for keyed modules |
| `MigrationScheduleMarker` / `PartCleanupScheduleMarker` | `Migration/Setup.cs`, `Cleaning/Setup.cs` | Per-key sentinels so a repeated keyed registration does not duplicate jobs |
