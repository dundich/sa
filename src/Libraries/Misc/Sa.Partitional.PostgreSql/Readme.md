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

HASH is a standalone root strategy for new tables. Combining it with LIST, RANGE, DEFAULT or AdoptTable is unsupported.
Time-based cleanup skips HASH. Create a plain table separately when no partitioning is needed.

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
