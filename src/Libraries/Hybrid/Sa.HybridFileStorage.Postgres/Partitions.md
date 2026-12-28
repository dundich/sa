# Tenant partitions and retention

[Provider](Readme.md) · [Русский](Partitions-ru.md)

By default (`TenantOnly`), each basket uses a dedicated table. First write or `EnsureAsync` creates a LIST leaf per tenant.
With 99 active tenants there are 99 leaves regardless of archive age. Set `PartitionByTenant = false`
before provisioning for a plain table. The primary key is `(tenant_id, path)`. Paths use a
case-sensitive C collation, up to 512 characters. Numeric folders remain part of the stable ID.
The row stores generated parent and file names, extension, size checked against the bytea payload,
content type, optional JSONB metadata, UUID version and creation, modification and expiry times.
Overwrites preserve creation time, refresh ETag and reset metadata and expiry. Native same-tenant
renames retain expiry. Native copies use destination retention. No version history is retained.

## Independent retention with Indexed

Use a distinct table prefix and settings for each new basket. Existing tables are not migrated.

```csharp
services.AddSaPostgreSqlFileStorage("reports", new PostgresFileStorageOptions
{
    TableName = "files",
    Basket = "reports",
    PartitionMode = FilePartitionMode.Indexed,
    IndexPartitions = 0,
    IndexModifiedAt = false,
    DataRetention = new FileRetention { Days = 30 },
    MetadataRetention = new FileRetention { Months = 36 },
    DataPartition = FilePartitionPeriod.Day,
    MetadataPartition = FilePartitionPeriod.Month,
    CleanupInterval = TimeSpan.FromMinutes(5),
    CleanupBatchSize = 1000
});
```

- `files_index` maps each unique `(tenant_id, path)` to the current ETag, content UUID, periods
  and deadlines. Zero creates a plain catalog. Positive `IndexPartitions` up to 1024 creates a fixed
  HASH layout on both columns. Disable `IndexModifiedAt` when frequent overwrites need HOT and
  modification time filters are uncommon.
- `files_meta` contains size, content type and JSON. `files_data` contains bytes. The `files` view
  joins the catalog to current metadata. Downloads by FileId read the catalog and payload in one
  query. `DownloadOptions.Locator` is optional and a stale hint falls back to the file address.
- All tenants share partitions. Indexed ignores `PartitionByTenant` and rejects tenant detach and drop.
  Choose `Day`, `Month` or `None` separately for each table. UTC expiration determines placement.
  `Sa.Partitional` provisions ranges on write and checks ownership before retirement.
  Changing granularity or HASH count requires new tables.

Use days or calendar months for each lifetime. Zero means permanent. Omitted `DataRetention`
uses `ExpireDays`. Omitted `MetadataRetention` follows the content deadline. Metadata always lasts
at least as long as content. Overwrites restart both lifetimes. `UploadOptions.ExpiresAt` sets the
content deadline and `NeverExpire` keeps both indefinitely. Copies use destination retention.
A native rename within a tenant and basket preserves both deadlines and the content UUID.

Content expiry raises `FileExpiredException` while metadata remains. Metadata expiry makes the file
invisible even without cleanup. Run a Generic Host with `CleanupInterval` for physical removal.
Completed days or months are dropped as units, permanent rows have separate leaves and `None`
uses row batches. After each UTC day the worker sweeps expired catalog entries in batches with
`FOR UPDATE SKIP LOCKED` and checks version and deadline again. Dropping a leaf briefly takes an
exclusive lock. A timeout defers work to the next run.

## Payload placement


```csharp
var options = new PostgresFileStorageOptions
{
    TableName = "files",
    PartitionMode = FilePartitionMode.TenantByExpiration,
    ExpireDays = 30,
    CleanupInterval = TimeSpan.FromMinutes(10)
};
```

| PartitionMode | Byte storage |
|---|---|
| TenantOnly | Inline, one LIST leaf per tenant |
| TenantByWriteTime | LIST by tenant then RANGE by UTC month of the last content write |
| TenantByExpiration | LIST by tenant then RANGE by UTC expiry month, with a separate infinity leaf for permanent files |

Both monthly layouts keep the catalog key `(tenant_id, path)` in `files`. The catalog replaces
`data` with `file_key uuid` and `data_period date`. The payload table `files__data` uses
`(tenant_id, data_period, file_key)`. Reserve six bytes for the table suffix. Time searches and
listings use the catalog. Downloads resolve the payload in one query.

Overwriting `pg://documents/42/report.pdf` across December and January leaves one file.
Version and create conditions apply to the catalog. A single transaction updates the pointer,
inserts new bytes and retires the previous bytes through a trigger. A deferred foreign key checks
the pointer. Conflict or rollback preserves the old file. Local rename keeps the payload period.
Cross-tenant transfers use the destination layout.

Monthly leaves are created on first write, which may wait for DDL locks. Provisioning needs table,
function and trigger creation privileges. Only TenantOnly supports `PartitionByTenant = false`.
Changing modes requires a fresh table and data migration. Keep the URI scheme, basket, tenant and
path to preserve existing date-free IDs.

After a partial expiry batch the worker checks up to 16 candidates from `__sa_file_periods`.
It verifies leaf identity and rechecks under lock before dropping a closed month with no references
and no payloads. Age alone never deletes files. Empty leaves remain if cleanup is disabled. Detach
and drop cover both branches in one transaction.

## Location hints

Monthly layouts return a [FileLocator](../Sa.HybridFileStorage/Operations.md) containing the payload
UUID and data period. The catalog has no metadata period. A hinted download checks tenant, path,
current UUID and period in one query. A native rename preserves the locator. A copy receives its own.
`TenantOnly` leaves the locator null. TenantOnly, TenantByWriteTime and TenantByExpiration report a common cleanup deadline for content
and metadata. Cleanup removes both, so subsequent reads report a missing file.

## Time filters and conditional operations

```csharp
var docs = storage.ForTenant(42).GetBasket("documents");
var file = docs.File("reports/2026.pdf");
var uploaded = await file.UploadAsync(stream, new UploadOptions
{
    ContentType = "application/pdf",
    MetadataJson = """{"year":2026}""",
    NeverExpire = true
}, ct);
var info = await file.GetInfoAsync(ct);
var query = new FolderQuery
{
    CreatedFrom = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero),
    CreatedBefore = new DateTimeOffset(2027, 1, 1, 0, 0, 0, TimeSpan.Zero),
    Pattern = "*.pdf"
};
await foreach (var item in docs.Folder("reports").SearchStreamAsync(query, ct))
    Console.WriteLine(item.FileId);

// Separate conditional deletion
await storage.DeleteAsync(uploaded.Id, new DeleteOptions { IfMatch = info.ETag! }, ct);
```

Use `ModifiedFrom` and `ModifiedBefore` for modification time. Lower bounds are inclusive
and upper bounds exclusive. PostgreSQL applies time filters before pagination. Use
`UploadOptions.IfMatch` to replace an exact version. Conditional writes, explicit expiry
and JSON require a single compatible provider. Creation time and non-null expiry are indexed.
Folder and modification indexes default on, extension off. Disabling creation keeps existing indexes.

## Retention in TenantOnly, TenantByWriteTime and TenantByExpiration

Zero `ExpireDays` keeps files indefinitely. Set positive days for default retention, or use
`UploadOptions.ExpiresAt` or `NeverExpire` per write. A Generic Host and a positive
`CleanupInterval` enable cleanup on writable registrations. Locked rows are skipped.
Files remain accessible until deleted in batches of at most `CleanupBatchSize` rows (1000 by default).
Monitor cleanup lag, WAL and vacuum. A million new paths each day produces 365 million rows per year.
At 100 KiB that is 37.38 TB of payload. For large objects consider S3.

Register application policy `ITenantStorageAuthorization` and `IStorageAudit`, then use
`services.AddSaHybridFileStorage(b => b.EnableTenantManagement())`. Each operation requires authorization.
Reads trust the configured table. Verify the basket-to-table mapping across services during deployment. Provisioning, explicit file deletion and scheduled cleanup check the basket registry.
Raw provider resolution is hidden. Example for permanent tenant removal follows.

```csharp
var manager = scope.ServiceProvider.GetRequiredService<ITenantStorageManager>();
await manager.EnsureAsync(42, "documents", ct);
var stats = await manager.GetStatisticsAsync(42, "documents", ct);
await manager.SuspendAsync(42, "documents", ct);
await manager.DetachAsync(42, "documents", ct);
await manager.DropAsync(42, "documents", ct);
```


Statistics include physical copies. Filesystem, memory and S3 require enumeration.
Suspend blocks local calls and revokes entire matching Access sessions. Other in-flight operations
can finish. Resume clears local suspension only. Stop writers across all instances and verify backups
before detach. Ensure, detach and drop require a single writable PostgreSQL provider. Detach and drop
also require partitioning and local suspension. The schema registry `__sa_file_tenants` tracks leaf
OID and state. Drop permanently destroys a detached leaf. Detach and drop prevent automatic recreation
across restarts. Reattaching requires a separate DBA procedure.

## Migration

Use a fresh table. Quiesce writes and back up the old data. Resolve duplicate normalized paths per tenant
explicitly. Parse known old IDs with `FileId.Parse(oldId, FileIdFormat.WithTimestamp)`, migrate payloads
and application references and verify counts and sizes before cutover. Legacy creation dates have day
precision. There is no automatic conversion.

## Compare layouts

From the repository root with Docker running, execute

```bash
dotnet run --project src/Tests/Sa.HybridFileStorage.PostgresTests -f net10.0 -- -method '*MonthlyStorageTests.CompareLayouts' -explicit only -showLiveOutput
```

The test writes 990 paths of 1 KiB across 99 tenants, overwrites them one month later and downloads
each file. One tenant holds half the files and 20% are permanent. Timings include partition creation
and sequential local database calls. Repeat with representative sizes, concurrency and retention
before choosing a production layout.

## File catalog experiments

These layouts are test fixtures only. Run all three comparisons in a private Testcontainers database.

```bash
dotnet run --project src/Tests/Sa.HybridFileStorage.PostgresTests -f net11.0 -- -class '*IndexedExperimentTests' -explicit only -showLiveOutput
```

A PostgreSQL 15.19 and .NET 11 run used 120,000 catalog entries, 37 tenants and fillfactor 80.
Each layout received 1,000 prepared point reads over the same sequence of paths in rotating order.
Timings include client round trips to the local server. A sample query plan accessed one leaf
for each HASH layout.

| HASH leaves | p50 / p95, µs | Initial indexes, KiB | Rotate 12,000 versions, ms | Root cleanup 10 × 1,000, ms |
|---|---:|---:|---:|---:|
| 0 | 170 / 591 | 6112 | 168 | 438 |
| 16 | 250 / 792 | 6976 | 198 | 624 |
| 64 | 246 / 839 | 8552 | 254 | 631 |

The plain catalog performed best at this scale. Repeat with representative path counts and
concurrency before choosing a modulus for larger installations.

The UUID comparison renamed 4,868 of 20,000 files of 256 bytes and changed each ETag.
A separate payload UUID kept the physical key stable during rename. The WAL delta fell
from about 5.30 to 2.78 MB and the catalog heap grew from 2,288 to 2,672 KiB.
Replacing contents changed both UUIDs. Replacement timings varied across .NET 10 and 11 runs.

The HOT comparison changed version and metadata expiry for the same 1,000 of 10,000 paths
over 20 transactions. It checks PostgreSQL counter deltas in each transaction.
With a UTC day index and fillfactor 80, all 20,000 same-day updates were HOT and indexes
stayed at 520 KiB. At fillfactor 100, 14.67% were HOT. Crossing the UTC day boundary or
indexing the changing exact timestamp yielded zero HOT updates.
