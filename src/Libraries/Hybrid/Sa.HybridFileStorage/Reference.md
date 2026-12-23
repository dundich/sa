# Result types and errors

[← Sa.HybridFileStorage](Readme.md) · [Русский](Reference-ru.md)

## Domain Types

### StorageResult

Returned by upload operations. Contains the canonical File ID and a publicly accessible URL.

```csharp
public sealed record StorageResult(
    string FileId,          // e.g. "fs://documents/42/report.pdf"
    string AbsoluteUrl,     // e.g. "C:\data\files\documents\42\report.pdf"
    string StorageType,     // e.g. "fs", "s3", "pg", "mem"
    DateTimeOffset UploadedAt);
```

### UploadFileInput

Input metadata for uploads.

```csharp
public sealed record UploadFileInput
{
    public int TenantId { get; init; }              // defaults to 0
    public string FileName { get; init; } = "";     // required at validation
    public static UploadFileInput Empty { get; }    // pre-created empty instance
}
```

### FileMetadata

Read-only metadata retrieved via `GetMetadataAsync`.

```csharp
public sealed class FileMetadata
{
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
