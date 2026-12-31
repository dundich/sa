# Result types and errors

[← Sa.HybridFileStorage](Readme.md) · [Русский](Reference-ru.md)

## Domain Types

### StorageResult

Persist `file.Address` for logical lookup or `Id.ToString()` for direct provider access. An HTTP(S) address may require authentication.
For S3, use `IFileUrlProvider.TryGetDownloadUrlAsync` for expiring links.

```csharp
public sealed record StorageResult
{
    public required FileId Id { get; init; }
    public string StorageType => Id.StorageType;
    public string? LocalPath { get; init; }
    public Uri? DownloadUrl { get; init; }
    public DateTimeOffset UploadedAt { get; init; }
}
```

### UploadFileInput

Input metadata for uploads.

```csharp
public sealed record UploadFileInput
{
    public int TenantId { get; init; }              // defaults to 0
    public string FileName { get; init; } = "";     // required at validation
    public FileWriteMode Mode { get; init; } = FileWriteMode.Overwrite;
    public string? ContentType { get; init; }
    public FailoverMode Failover { get; init; } = FailoverMode.OnAnyError;
    public static UploadFileInput Empty { get; }    // pre-created empty instance
}
```

### FileMetadata

Read-only metadata retrieved via `TryGetInfoAsync`.

```csharp
public sealed class FileMetadata
{
    public long? Length { get; init; }
    public string? ContentType { get; init; }
    public string? ETag { get; init; }
    public DateTimeOffset? CreatedAt { get; init; }
    public DateTimeOffset? LastModifiedAt { get; init; }
    public required string Basket { get; init; }
    public required string FileName { get; init; }
    public int TenantId { get; init; }
    public required string StorageType { get; init; }
}
```

## Exceptions

| Exception | When thrown |
|-----------|------------|
| `HybridFileStorageNoAvailableException` | No storage is available for the operation: no provider is registered for the basket, no storage recognizes the file ID, or every candidate was vetoed by an interceptor |
| `HybridFileStorageWritableException` | A write (upload or delete) was attempted while every candidate storage is read-only |
| `HybridFileStorageAggregateException` | Provider errors were collected during failover and no storage produced an answer |
| `BatchOperationException<T>` | Thrown by `BatchResult.ThrowIfHasErrors()` when at least one batch item failed |


## Metadata and telemetry

S3 reads length, content type, ETag and last modification time from HEAD. Filesystem reports
length and file timestamps. Memory retains size, type and timestamps. PostgreSQL reads
size, content type, ETag, creation and modification times.
Missing timestamps and ETags remain null. Content type falls back to the file extension
and then `application/octet-stream`.

Subscribe with `HybridStorageTelemetry.Name` (`Sa.HybridFileStorage`) via
`AddSource` for tracing and `AddMeter` for metrics in the application.
Each provider attempt emits a `file.upload`, `file.download`, `file.metadata` or `file.delete`
span. Copies appear as reads and writes.

| Metric | Meaning |
|---|---|
| `sa.hybrid.operations` | Attempts including misses and cancellations |
| `sa.hybrid.duration` | Attempt duration in seconds |
| `sa.hybrid.bytes` | Bytes read, including partial reads and retries |
| `sa.hybrid.failovers` | Attempts after an error or miss |
| `sa.hybrid.errors` | Errors excluding caller cancellation |

Metric tags are limited to `operation`, `storage.type` and, where applicable, `outcome`.

Exceptions from metric and trace callbacks leave the provider result intact.
If a listener throws as an upload finishes, Hybrid returns the committed result
without repeating the write on the next provider.
