# Result types and errors

[← Sa.HybridFileStorage](Readme.md) · [Русский](Reference-ru.md)

## Domain Types

### StorageResult

Persist the original `FileId` string. The `Id` property parses it using the provider layout.
`AbsoluteUrl` may contain a disk path, an identifier or an object address.
`DownloadUrl` returns only an HTTP(S) address, which may require authentication.

```csharp
public sealed record StorageResult
{
    public required string FileId { get; init; }
    public FileIdFormat Format { get; init; }
    public FileId Id { get; }
    public required string AbsoluteUrl { get; init; }
    public Uri? DownloadUrl { get; }
    public required string StorageType { get; init; }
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

Read-only metadata retrieved via `GetMetadataAsync`.

```csharp
public sealed class FileMetadata
{
    public long? Length { get; init; }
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
