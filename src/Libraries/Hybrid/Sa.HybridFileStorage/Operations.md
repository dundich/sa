# Upload, retrieve and copy files

[← Sa.HybridFileStorage](Readme.md) · [Русский](Operations-ru.md)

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

Console.WriteLine($"Uploaded: {result.FileId}");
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
bool found = await storage.DownloadAsync(result.FileId, async (stream, token) =>
{
    using var reader = new StreamReader(stream, Encoding.UTF8);
    string content = await reader.ReadToEndAsync(token);
    Console.WriteLine(content);
}, ct);

// Copy to another stream
using var destination = new FileStream(@"C:\output\copy.pdf", FileMode.Create);
await storage.DownloadAsync(result.FileId, async (source, token) =>
    await source.CopyToAsync(destination, 81920, token),
    ct);
```

### Delete

```csharp
bool deleted = await storage.DeleteAsync(result.FileId, ct);
if (deleted)
    Console.WriteLine("File removed.");
else
    Console.WriteLine("File not found.");
```

### Get Metadata

```csharp
var metadata = await storage.GetMetadataAsync(result.FileId, ct);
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
// Copy within same basket
var copied = await storage.CopyToBasketAsync(
    fileId: "fs://documents/42/report.pdf",
    basket: "archive",
    ct: ct);

// Customise upload metadata during copy
var renamed = await storage.CopyToBasketAsync(
    fileId: "fs://documents/42/report.pdf",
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
        "fs://documents/1/a.pdf",
        "fs://documents/2/b.pdf",
        "s3://uploads/3/c.pdf",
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
    Console.WriteLine($"Copied: {ok.FileId}");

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
