# Tenant partitions and retention

[Provider](Readme.md) · [Русский](Partitions-ru.md)

Each basket uses a dedicated table. First write or `EnsureAsync` creates a LIST leaf per tenant.
With 99 active tenants there are 99 leaves regardless of archive age. Set `PartitionByTenant = false`
before provisioning for a plain table. The primary key is `(tenant_id, path)`. Paths use a
case-sensitive C collation, up to 512 characters. Numeric folders remain part of the stable ID.
The row stores generated parent and file names, extension, size checked against the bytea payload,
content type, optional JSONB metadata, UUID version and creation, modification and expiry times.
Overwrites preserve creation time, refresh ETag and reset metadata and expiry. Native same-tenant
renames retain expiry. Native copies use destination retention. No version history is retained.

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

## Retention and management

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
