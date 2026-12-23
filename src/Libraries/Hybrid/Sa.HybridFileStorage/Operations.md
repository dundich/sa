# Upload, retrieve and copy files

[← Sa.HybridFileStorage](Readme.md) · [Русский](Operations-ru.md)

## Scoped uploads and reads

```csharp
var docs = storage.GetBasket("documents").ForTenant(42);
var file = await docs.UploadAsync("2024/report.txt", source, ct);
var info = await storage.GetInfoAsync(file.Id, ct);
await storage.DownloadToAsync(file.Id, destination, ct);
string text = await storage.ReadAllTextAsync(file.Id, 1024 * 1024, ct);

var input = new UploadFileInput
{
    TenantId = 42, FileName = "copy.txt", Failover = FailoverMode.OnTransientError
};
await storage.UploadFromFactoryAsync("documents", input,
    _ => ValueTask.FromResult<Stream>(File.OpenRead(path)), ct);
```

`ForTenant` supplies the tenant for uploads. The application remains responsible for authorization.
Parse persisted IDs offline with `FileId.Parse(key)`. Only `pg` defaults to timestamps.
Pass `FileIdFormat.WithTimestamp` for custom PostgreSQL schemes. Numeric directories such as
`2024/` are preserved in S3 and filesystem names.

As of 0.23 filesystem metadata opens the file and S3 metadata performs HEAD. On a miss,
`TryGetInfoAsync` returns null, `ExistsAsync` and `TryDownloadToAsync` return false,
and `GetInfoAsync` and `DownloadToAsync` throw `FileNotFoundException`. Length may be unknown.
Download callbacks are never replayed once started. `DownloadToFileAsync` creates a new file
and can leave partial output on failure. `ReadAllBytesAsync` and `ReadAllTextAsync` throw
`IOException` when the byte limit is exceeded.

For non-seekable input, `UploadFromFactoryAsync` opens and disposes one stream per attempt.
Directly supplied streams remain caller-owned. `Disabled` propagates the first provider error.
`OnTransientError` retries timeouts, transient database failures, HTTP transport errors and
HTTP 408, 429 or 5xx. The default is `OnAnyError`. Caller cancellation stops the operation.

### Writes and moves

`UploadFileInput.Mode` defaults to `Overwrite`, subject to folder policy.
`CreateUnique` adds a random suffix before the extension once per upload.
`CreateNew` checks key uniqueness within one provider and disables failover on error.
Memory and PostgreSQL support it. Filesystem and S3 throw `NotSupportedException` before
reading the stream. Check `storage.Capabilities.HasFlag(StorageCapabilities.CreateNew)` for availability.
PostgreSQL keys include the UTC upload day. S3 supports an explicit `ContentType`.

`CopyAsync(id, basket, ct)` retains tenant and name. `MoveAsync` copies and then deletes the source.
The destination may overwrite an existing file. Moves are non-atomic. Exclude concurrent writes
and use an unambiguous source. Check `SourceDeleted` on the result. If deletion throws,
including cancellation, recover the committed copy from `exception.Data["Destination"]`.

## CRUD Examples

### Upload

Upload accepts a `basket` name (scope/container), metadata, and a `Stream`. The hybrid layer finds a writable provider matching the basket and uploads the file.

```csharp
// Upload from a Stream
using var stream = File.OpenRead(@"C:\temp\document.pdf");
var result = await storage.UploadAsync(
    basket: "documents",
    input: new UploadFileInput { FileName = "document.pdf", TenantId = 42 },
    fileStream: stream,
    cancellationToken: ct);

Console.WriteLine($"Uploaded: {result.Id}");
// Output: fs://documents/42/document.pdf
```

Copy a local file directly:

```csharp
var result = await storage.CopyFromFileAsync(
    filePath: @"C:\temp\image.png",
    basket: "images",
    input: new UploadFileInput { FileName = "avatar.png", TenantId = 7 },
    ct: ct);
```

### Download

Download delegates the file stream to a callback `Func<Stream, CancellationToken, Task>`. This avoids loading the entire file into memory.

```csharp
// Process stream inline
bool found = await storage.TryDownloadAsync(result.Id, async (stream, token) =>
{
    using var reader = new StreamReader(stream, Encoding.UTF8);
    string content = await reader.ReadToEndAsync(token);
    Console.WriteLine(content);
}, ct);

// Copy to another stream
using var destination = new FileStream(@"C:\output\copy.pdf", FileMode.Create);
await storage.DownloadAsync(result.Id, async (source, token) =>
    await source.CopyToAsync(destination, 81920, token),
    ct);
```

### Delete

```csharp
bool deleted = await storage.TryDeleteAsync(result.Id, ct);
if (deleted)
    Console.WriteLine("File removed.");
else
    Console.WriteLine("File not found.");
```

### Get Metadata

```csharp
var metadata = await storage.TryGetInfoAsync(result.Id, ct);
if (metadata != null)
{
    Console.WriteLine($"Basket: {metadata.Basket}");
    Console.WriteLine($"Tenant: {metadata.TenantId}");
    Console.WriteLine($"Name:   {metadata.FileName}");
    Console.WriteLine($"Type:   {metadata.StorageType}");
}
```

## Cross-Basket Copying

Move or duplicate files between baskets (even across different providers):

```csharp
// Copy to another basket
var copied = await storage.CopyToBasketAsync(
    fileId: FileId.Parse("fs://documents/42/report.pdf"),
    basket: "archive",
    ct: ct);

// Customise upload metadata during copy
var renamed = await storage.CopyToBasketAsync(
    fileId: FileId.Parse("fs://documents/42/report.pdf"),
    basket: "backup",
    configure: meta => new UploadFileInput
    {
        TenantId = meta.TenantId,
        FileName = $"renamed-{meta.FileName}"  // change the name
    },
    ct: ct);
```

## Batch Operations

High-throughput parallel file operations with progress reporting and error handling:

```csharp
// Batch copy with parallelism
var batchResult = await storage.CopyToScopeBatchAsync(
    fileIds:
    [
        FileId.Parse("fs://documents/1/a.pdf"),
        FileId.Parse("fs://documents/2/b.pdf"),
        FileId.Parse("s3://uploads/3/c.pdf"),
    ],
    basket: "archive",
    options: new BatchOptions
    {
        MaxDegreeOfParallelism = 8,
        ContinueOnError = true,
        OperationTimeout = TimeSpan.FromSeconds(30),
        Progress = new Progress<BatchOperationProgress>(p =>
        {
            Console.WriteLine($"{p.Completed}/{p.Total} — OK:{p.Succeeded} Fail:{p.Failed}");
        })
    },
    ct: ct);

foreach (var ok in batchResult.Succeeded)
    Console.WriteLine($"Copied: {ok.Id}");

foreach (var err in batchResult.Failed)
    Console.WriteLine($"Failed #{err.Index}: {err.FileId} — {err.Exception.Message}");

// Or throw on any failure
batchResult.ThrowIfHasErrors();  // throws BatchOperationException<StorageResult>
```

### BatchResult&lt;T&gt;

| Member | Type | Description |
|--------|------|-------------|
| `Succeeded` | `IReadOnlyList<T>` | Successful results |
| `Failed` | `IReadOnlyList<BatchError>` | Errors with file ID and exception |
| `Total` | `int` | Total items processed |
| `HasErrors` | `bool` | Whether any operation failed |
| `ThrowIfHasErrors()` | `void` | Throws `BatchOperationException<T>` if failures occurred |

### BatchOptions

| Property | Description | Default |
|----------|-------------|---------|
| `MaxDegreeOfParallelism` | Concurrent operations | `4` |
| `ContinueOnError` | Keep going after individual failures | `true` |
| `OperationTimeout` | Per-operation timeout (`0` = infinite) | `0` |
| `Progress` | `IProgress<BatchOperationProgress>` reporter | `null` |
