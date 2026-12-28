# Sa.Partitional.PostgreSql

[0.23 · LIST / RANGE / HASH · PreCreate · Retention · PlanCleanupAsync](Retention.md)

[Русский](Readme-ru.md)

Declarative PostgreSQL table partitioning library for .NET 10 — supports **range** (day / month / year), **list** and **hash** partitioning with automated migration, cleanup scheduling, and in-memory caching.

[Choose LIST and RANGE](Layouts.md) · [Plan, inspect and clean up](Cleanup.md)

## HASH on a composite key

Inside AddSchema, select a fixed partition count and ordered key.

```csharp
schema.AddTable("files_index", "tenant_id int", "path text", "version uuid")
    .PartitionByHash(16, "tenant_id", "path")
    .WithFillFactor(80);
```

On `MigrateAsync(ct)` the library creates all 16 leaves in one batch independently of the date window.
The primary key includes the first declared field and every HASH column once, here `(tenant_id, path)`.
Subsequent runs verify the key and modulus. Changing either requires moving the rows to a new table.

## HASH under LIST and RANGE

Inside `AddSchema`, use `ThenByHash` as the final level. Configure the time window before that call.

```csharp
schema.AddTable("readings", "id bigint", "device_id int", "day date")
    .PartitionByDay("day").DropAfter(TimeSpan.FromDays(30))
    .ThenByHash(4, "device_id");

schema.AddTable("catalog", "tenant_id int", "path text")
    .PartitionByList("tenant_id")
    .ThenByHash(4, "path").WithBranches([42], [57]);

schema.AddTable("events", "id bigint", "tenant_id int", "day date")
    .PartitionByList("tenant_id").ThenByRange("day", PgPartBy.Day)
    .PreCreate(1).DropAfter(TimeSpan.FromDays(7))
    .ThenByHash(4, "id").WithBranches([42], [57]);
```

Each day of `readings` has four leaves by device. Each tenant in `catalog` has four leaves by path.
For `events` the initial migration creates 2 tenants × 2 days (today and tomorrow) × 4 buckets = 16 leaves.
The primary key is `(id, tenant_id, day)`. Choose a HASH key that varies within a branch, such as
`id` inside a tenant. A constant key routes every row to the same bucket.

`MigrateAsync(ct)` creates all remainders for each branch or period. For another tenant use
`EnsureListAsync("catalog", [73], ct)` or `EnsureRangeAsync("events", date, [73], ct)`.
Cleanup drops or archives a period together with all its leaves in one transaction.
Time-based cleanup skips tables without RANGE.

A typical name is `events__42__y2026m12d28__h3`. For nested HASH, generated names exceeding 63 UTF-8
bytes use a prefix trimmed at a character boundary, 24 hex digits of the full name’s SHA-256 digest
and the standard date and remainder suffix. This includes intermediate branches.
`WithLongPartitionName` takes precedence. The root must fit the limit.

HASH requires new tables without DEFAULT or AdoptTable. Changing the layout, modulus or key order
requires migrating data to a new table.

## Installation

```bash
dotnet add package Sa.Partitional.PostgreSql
```

## Requirements

- **.NET 10**, Native AOT compatible.
- Transitive dependencies: `Sa.Data.PostgreSql` (Npgsql wrapper with a retry strategy), `Sa.Schedule` (background jobs).
- **Logging must be resolvable from DI** — the repository and the migration service take `ILogger<T>`. ASP.NET Core and Worker hosts provide it out of the box; a bare `ServiceCollection` needs `services.AddLogging()`.

## Create daily partitions

Use a test database and a role allowed to create tables. Set `PG_CONNECTION` and run the host. This example leaves cleanup disabled.

```csharp
using Sa.Partitional.PostgreSql;

builder.Services.AddSaPartitional(pg => pg
    .WithConnectionString(Environment.GetEnvironmentVariable("PG_CONNECTION")!)
    .WithMigration(m =>
    {
        m.AsBackgroundJob = true;
        m.ForwardDays = 3;
    })
    .WithTables((_, tables) => tables.AddSchema("public", schema =>
        schema.AddTable("events", "id bigint NOT NULL", "created_at bigint NOT NULL")
            .PartitionByRange("created_at", PgPartBy.Day))));
```

`ForwardDays = 3` covers today and the next two days. After the first pass, check the tree in PostgreSQL.

```sql
SELECT relid FROM pg_partition_tree('public.events'::regclass);
```

Use range partitions for time windows. Add list partitioning when tenants need separate branches. Set a retention policy only after deciding whether old data must be archived or deleted.

## LIST without time partitions

For a directory or file catalog, stop at the last LIST level.


```csharp
schema.AddTable("files", "path text", "tenant_id int")
    .PartitionByList("tenant_id")
    .WithBranches([42]);

await manager.MigrateAsync(ct);
await manager.EnsureListAsync("files", [100], ct);
```

The key includes `path` and `tenant_id`. No `created_at` is added.
Nested LIST keys and `WithDefaultPartition()` work. Supply one value per level.
Migration emits each branch once per run regardless of the window. Date cleanup skips these tables.
Use an explicit RANGE for time-based partitions. Changing the tree requires a separate data migration.

## Guides

[Browse the guides on GitHub](https://github.com/dundich/Sa/tree/main/src/Libraries/Misc/Sa.Partitional.PostgreSql)

- [Connect a database and isolate modules](Registration.md)
- [Choose partition keys and adopt a table](Strategies.md)
- [Tune caching, migration and cleanup](Maintenance.md)
- [Define schemas and tables](Tables.md)
- [Call partition services directly](Services.md)
- [How the module works](Architecture.md)

## Repository without scheduled jobs

`services.AddSaPartitionRepository("files")` registers a keyed `IPartRepository` with its SQL builder.
Register logging and a shared PostgreSQL source, or chain `.AddDataSource(...)` to select a dedicated
source. Use the returned `IPartitionBuilder` for table declarations. This registration starts no
migration or cleanup jobs.
The module key must be unique and cannot be `default`. Extend it with `ConfigureSaPartitional`.

## License

MIT

[Shared partition registry and PostgreSQL catalogs / Общий реестр и каталоги PostgreSQL](Catalog.md)

## DDL in an application transaction

`PartitionDdl` generates SQL for one RANGE or HASH root. Supply trusted field definitions through
`ITableBuilder`. Execute `CreateRootSql()` and then `CreateRangeSql(date)` for RANGE.
Bind Unix seconds as `@cutoff` and an integer `@limit` to `CompletedRangesSql()`.
The application selects a safe cutoff for `DropRangeSql(date, cutoff)`. It checks the period
boundary and verifies ownership under a lock before dropping the leaf.
