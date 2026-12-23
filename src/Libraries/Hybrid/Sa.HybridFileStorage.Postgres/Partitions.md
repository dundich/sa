# Manage partitions and retention

[← Sa.HybridFileStorage.Postgres](Readme.md) · [Русский](Partitions-ru.md)

## Overview

`PostgresFileStorage` implements `IFileStorage` backed by PostgreSQL. File binary data is stored as `BYTEA` columns in a partitioned table. Key characteristics:

- **Keyed registration** — every registration owns its table, its settings, its migration and its cleanup schedule; several independent storages coexist in one container
- **Automatic partitioning** — declarative list + range partitioning via `Sa.Partitional.PostgreSql`
- **Automatic data source** — a chained `AddDataSource(...)` is optional: without one the storage reuses the default `IPgDataSource` or an already-registered `NpgsqlDataSource`
- **Upsert semantics** — `ON CONFLICT DO UPDATE` handles re-uploads transparently
- **Scheduled migrations** — background job pre-creates future partitions
- **Background cleanup** — drops old partitions beyond retention period
- **Non-seekable stream handling** — buffers unseekable streams into an internal pooled stream
- **Timestamp in File ID** — includes Unix seconds for range partition resolution

## Partitioning

Files are stored in a partitioned table with dual partitioning strategy:

1. **List partitioning** — by `(tenant_id, basket)` tuple
2. **Range partitioning** — by `created_at` (date)

### Schema auto-creation

The provider uses `Sa.Partitional.PostgreSql` to manage partitions:

```sql
-- Auto-created table structure (abridged):
CREATE TABLE public.files (
    id         TEXT NOT NULL,
    name       VARCHAR(512) NOT NULL,
    size       BIGINT NOT NULL,
    file_ext   VARCHAR(64) NOT NULL,
    tenant_id  INT NOT NULL,
    basket     VARCHAR(63) NOT NULL,
    data       BYTEA NOT NULL,
    created_at BIGINT NOT NULL,       -- range key, Unix seconds (UTC midnight of the upload day)
    CONSTRAINT pk_files PRIMARY KEY (id, tenant_id, basket, created_at)
) PARTITION BY LIST (tenant_id);

-- The tree is nested, not two independent strategies:
--   PARTITION BY LIST (tenant_id)  →  PARTITION BY LIST (basket)  →  PARTITION BY RANGE (created_at)
-- Each (tenant_id, basket) pair therefore gets its own set of date partitions.
```

> Each tenant (and basket) gets its own set of date partitions, so the default `PartByRange.Day`
> with `ExpireDays = 365 * 3` keeps about 1095 leaf partitions per tenant. With many tenants pick
> `PartByRange.Month` or `Year`, or a shorter retention — the partition count is the operational
> cost of this layout.

### Partition strategies

| Strategy | `PartByRange` value | Use case |
|----------|------------------|----------|
| Day | `PartByRange.Day` | High-volume systems, fine-grained cleanup |
| Month | `PartByRange.Month` | Medium volume, balanced granularity |
| Year | `PartByRange.Year` | Low volume, simple management |

### Migration schedule

Every registration configures its **own** migration schedule. New partitions are pre-created in
advance (default: `MigrationScheduleForwardDays = 2`) via a background job:

```csharp
options.MigrationScheduleForwardDays = 2;
```

### Cleanup schedule

Every registration configures its **own** cleanup schedule: old partitions beyond the
registration's retention period are dropped:

```csharp
options.ExpireDays = 365 * 3;  // drop this storage's partitions older than 3 years
```

## Scheduled Maintenance

Each registration registers its own two background jobs:

| Job | Purpose | Configuration |
|-----|---------|--------------|
| **Migration** | Pre-create this storage's upcoming partitions | `forwardDays`, `asBackgroundJob` |
| **Cleanup** | Drop this storage's old partitions after its retention | `dropPartsAfterRetention` (TimeSpan) |

Both run as background hosted services and use the same PostgreSQL connection pool as the
storage.

## Data Model

The underlying table structure:

| Column | Type | Purpose |
|--------|------|---------|
| `id` | `TEXT` | Canonical File ID (primary key part) |
| `name` | `VARCHAR(512)` | Original file name |
| `size` | `BIGINT` | File size in bytes |
| `file_ext` | `VARCHAR(64)` | File extension (e.g., "pdf", "png") |
| `tenant_id` | `INT` | Tenant identifier (list partition key) |
| `basket` | `VARCHAR(63)` | Container/scope name (list partition key) |
| `data` | `BYTEA` | Raw file binary content |
| `created_at` | `BIGINT` | Upload date (UTC midnight as Unix seconds, range partition key) |

`size` and `created_at` are `BIGINT`: the provider writes the stream length and the Unix
timestamp as 64-bit values.
