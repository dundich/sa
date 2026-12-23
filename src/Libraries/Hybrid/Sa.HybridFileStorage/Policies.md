# Intercept writes or limit access

[← Sa.HybridFileStorage](Readme.md) · [Русский](Policies-ru.md)

## Interceptors

Lifecycle hooks for upload/download/delete operations. Implement one of the three interfaces:

```csharp
public interface IUploadInterceptor
{
    // Return false to reject the upload
    ValueTask<bool> CanUploadAsync(IFileStorage storage, UploadFileInput input, Stream fileStream, CancellationToken ct);
    ValueTask AfterUploadAsync(IFileStorage storage, StorageResult result, CancellationToken ct);
    ValueTask OnUploadErrorAsync(IFileStorage storage, Exception exception, CancellationToken ct);
}

public interface IDownloadInterceptor { /* CanDownloadAsync / AfterDownloadAsync / OnDownloadErrorAsync */ }
public interface IDeleteInterceptor  { /* CanDeleteAsync / AfterDeleteAsync / OnDeleteErrorAsync */ }
```

Example — reject uploads of specific filenames:

```csharp
public class DeniedExtensionInterceptor : IUploadInterceptor
{
    private static readonly HashSet<string> DeniedExtensions = ["exe", "bat", "cmd"];

    public ValueTask<bool> CanUploadAsync(IFileStorage storage, UploadFileInput input, Stream fileStream, CancellationToken ct)
    {
        var ext = Path.GetExtension(input.FileName)?.TrimStart('.').ToLowerInvariant();
        return ValueTask.FromResult(!DeniedExtensions.Contains(ext));
    }

    public ValueTask AfterUploadAsync(IFileStorage storage, StorageResult result, CancellationToken ct)
        => ValueTask.CompletedTask;

    public ValueTask OnUploadErrorAsync(IFileStorage storage, Exception exception, CancellationToken ct)
        => ValueTask.CompletedTask;
}
```

Register interceptors through the fluent builder:

```csharp
builder.Services.AddSaHybridFileStorage(cfg => cfg
    .ConfigureInterceptors((sp, container) =>
    {
        container.AddUploadInterceptor(new DeniedExtensionInterceptor());
        container.AddDownloadInterceptor(new LoggingDownloadInterceptor());
    }));
```

Built-in logging interceptors are available via `.AddLogging()`.

## Read-Only Mode

Set `IsReadOnly = true` on any provider to prevent writes. Attempted writes throw `HybridFileStorageWritableException`:

```csharp
builder.Services.AddSaFileSystemFileStorage("readonly", b => b
    .Options(ob => ob.Configure(x =>
    {
        x.IsReadOnly = true; // uploads/deletes will fail
    }))
    .TempFolder(tb => tb.Options(ob => ob.Configure(folder =>
        folder.RootPath = @"C:\readonly\data"))));
```

## Settings Reference

### FileSystemStorageOptions

| Property | Description | Default |
|----------|-------------|---------|
| `Basket` | Scope/container name | `"share"` |
| `StorageType` | Scheme prefix in File ID | `"fs"` |
| `IsReadOnly` | Prevent writes | `false` |

The storage root and the file-I/O policy are configured on the keyed temp folder through the
mandatory `TempFolder(...)` channel (`RootPath`, `MaxAge`, `TouchDebounce`, ...). The registration
is named-only: `AddSaFileSystemFileStorage(name, b => b…TempFolder(…))`. See
[`Sa.HybridFileStorage.FileSystem/Readme.md`](../Sa.HybridFileStorage.FileSystem/Readme.md)
for pre/post-initialisation, configuration binding, and migration from `BasePath`.

### S3FileStorageOptions

| Property | Description | Default |
|----------|-------------|---------|
| `Endpoint` | S3 endpoint URL | *(required)* |
| `AccessKey` | S3 access key | *(required)* |
| `SecretKey` | S3 secret key | *(required)* |
| `Bucket` | Bucket name | *(required)* |
| `Basket` | Scope/container name | `"share"` |
| `Region` | Region for SigV4 signing | `"eu-central-1"` |
| `StorageType` | Scheme prefix in File ID | `"s3"` |
| `IsReadOnly` | Prevent writes | `false` |
| `TotalRequestTimeout` | Per-request timeout | `180 sec` |
| `ConnectionPoolLifetime` | Connection pool lifetime | `15 min` |
| `HandlerLifetime` | HttpClient handler lifetime | `∞` (infinite) |

Configured through the standard options pipeline — see
[`Sa.HybridFileStorage.S3/Readme.md`](../Sa.HybridFileStorage.S3/Readme.md)
for pre/post-initialisation, configuration binding and validation.

### PostgresFileStorageOptions

Flat options (no nested `PartOptions`/`CleanupOptions`/`StorageOptions`):

| Property | Description | Default |
|----------|-------------|---------|
| `SchemaName` | PostgreSQL schema (auto-detected from search_path if not set) | `"public"` |
| `TableName` | Table for file data | `"files"` |
| `StorageType` | Scheme prefix in File ID | `"pg"` |
| `Basket` | Scope/container name | `"share"` |
| `PgPartBy` | Partitioning granularity | `PgPartBy.Day` |
| `MigrationScheduleForwardDays` | Days ahead to pre-create partitions | `2` |
| `ExpireDays` | Auto-cleanup threshold (days) | `365 * 3` |
| `IsReadOnly` | Prevent writes | `false` |

### InMemoryFileStorageOptions

| Property | Description | Default |
|----------|-------------|---------|
| `Basket` | Scope/container name | `"share"` |
| `MaxSizeBytes` | Total byte limit (`0` = unlimited) | `1 GB` |
| `IsReadOnly` | Prevent writes | `false` |
