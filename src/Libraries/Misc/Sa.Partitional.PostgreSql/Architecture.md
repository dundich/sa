# How the module works

[← Sa.Partitional.PostgreSql](Readme.md) · [Русский](Architecture-ru.md)

## Properties

The library gathers everything needed for partitioning into three setting types, a fluent builder, and three public services. Below is a tour of the features with links to the details.

### Partition management

- **Auto-migration** — a background job pre-creates future partitions so INSERT does not stall on CREATE. [`PartitionMigrationSettings`](Maintenance.md#migration), [`IPartitionMigrationService`](Services.md#api-migration)
- **Guard against gaps.** A *gap* is an INSERT into a partition that does not yet exist — either the insert fails, or (with [`WithDefaultPartition()`](Tables.md#fluent-builder-api)) it lands in the catch-all. Migration creates partitions ahead of time — for several days/months forward (`ForwardDays`) — so traffic never falls into a void. [`PartitionMigrationSettings`](Maintenance.md#migration)
- **Auto-cleanup** — moves old partitions out of circulation: [`Drop`](Maintenance.md#cleanup-mode-drop) (delete) or [`Archive`](Maintenance.md#cleanup-mode-archive) (move into an archive schema), with an opt-in prune of empty list branches. [`PartitionCleanupSettings`](Maintenance.md#cleanup), [`IPartitionCleanupService`](Services.md#api-cleanup)
- **In-memory cache** of partition metadata — a lookup never hits the database. [`PartitionCacheSettings`](Maintenance.md#partcache)
- **Programmatic control** — [`IPartitionManager`](Services.md#api-manager): `MigrateAsync`, `EnsurePartsAsync`, manual window control.
- **Adoption of an existing table** — [`AdoptTable`](Strategies.md#adopting-an-existing-plain-table) converts a plain table with data once and continues managing its partitions.

### Fluent Builder

- **Range and list partitioning**, combinable hierarchically to any nesting level. [`Supported strategies`](Strategies.md#supported-strategies)
- **Multiple levels on one table**: `PartByList` + `PartByRange` + `TimestampAs`. [`Fluent Builder API`](Tables.md#fluent-builder-api)
- **Tuning**: `WithFillFactor`, `WithPartSeparator`, `WithPartTablePostfix`, custom constraint and post-SQL hooks.

### Default partition

- **Catch-all** for rows that matched no partition, enabled via [`WithDefaultPartition()`](Tables.md#fluent-builder-api). [`Fluent Builder API`](Tables.md#fluent-builder-api)
- Needed when other services write into the table without knowing about partitioning: while the right partition does not exist yet, those rows accumulate in `def$` instead of breaking the insert. [`Quick start`](Readme.md)
- **Removes the conflict on partition creation.** When the migration creates the real partition, PostgreSQL refuses if `def$` already holds rows that belong to it. The library moves those rows out of `def$` into the new partition without collisions — through a staging table inside a transaction — so the catch-all never blocks later migrations. [`Behaviour notes`](Maintenance.md#behaviour-notes)

### Cleanup modes

- **Drop** — physical removal (`DROP TABLE`). Good for ephemeral data (outbox, audit, logs). [`CleanupMode = Drop`](Maintenance.md#cleanup-mode-drop)
- **Archive** — move into a separate schema (`ALTER TABLE ... SET SCHEMA`). The archive schema is created automatically; the table keeps its name. [`CleanupMode = Archive`](Maintenance.md#cleanup-mode-archive)

### Named modules

- Each module has its own tables, cache, and migration/cleanup schedulers. Split them by database (`AddDataSource`) or by business logic (keyed `AddSaPartitional("name", ...)`). [`Quick start`](Readme.md)

### Settings

- Bind to [`configuration`](Registration.md#configuration--the-options-pipeline) or [`code`](Maintenance.md#settings-in-code--full-reference) through one pipeline (`Microsoft.Extensions.Options`), one named instance per module.
- All three setting types: [`PartitionCacheSettings`](Maintenance.md#partcache), [`PartitionMigrationSettings`](Maintenance.md#migration), [`PartitionCleanupSettings`](Maintenance.md#cleanup).

### General

- **Everything computes in UTC** — partition names, range boundaries, and cache windows do not depend on the host time zone. [`Behaviour notes`](Maintenance.md#behaviour-notes)
- Manual and scheduled maintenance invalidate the local cache even after partial changes. Other processes can retain old entries for up to `CacheTtl`.
- Partition name formats — in [`Naming conventions`](Services.md#naming-conventions).

## Documentation

| Document | Contents |
|----------|----------|
| [Guide](Guide.md) | Detailed setup, builder DSL, `StrOrNum`, date ranges, generated DDL |
| [API Reference](ApiReference.md) | Interface signatures, architecture diagram, internal components |

## Architecture

```
┌─────────────────────┐
│  IPartitionManager  │  ← Public entry point
├─────────────────────┤
│  IPartitionMigrationService  │  ← Pre-create future partitions
│  IPartitionCleanupService│  ← Drop old partitions
├─────────────────────┤
│  IPartRepository    │  ← DDL execution (CREATE/DROP PARTITION)
│  ISqlBuilder        │  ← SQL template generation
│  IPartCache         │  ← In-memory metadata cache
├─────────────────────┤
│  MigrationJob       │  ← IJob wrapper for Sa.Schedule
│  PartCleanupJob     │  ← IJob wrapper for Sa.Schedule
└─────────────────────┘
```

## Dependencies

- `Sa.Data.PostgreSql` — Npgsql client wrapper with retry strategy
- `Sa.Schedule` — Background job scheduling infrastructure
