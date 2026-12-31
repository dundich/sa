# Upload and retrieve objects

[← Sa.HybridFileStorage.S3](Readme.md) · [Русский](Operations-ru.md)

## Logical paths through Hybrid

Inject `IHybridFileStorage` and replace `documents` with the configured basket name.

```csharp
var file = hybridStorage.GetBasket("documents").ForTenant(42).Folder("reports").File("report.pdf");
await file.UploadAsync(source, ct);
FilePath address = file.Address;
await hybridStorage.File(address).DownloadAsync(destination, ct);
```

See [logical addresses](../Sa.HybridFileStorage/Baskets.md) for persistence between requests.
The following sections cover provider keys and direct operations.

## Overview

`S3FileStorage` implements `IFileStorage` backed by any S3-compatible service (AWS S3, MinIO, DigitalOcean Spaces, etc.). Key characteristics:

- **Auto bucket creation** — creates the target bucket on first upload if it doesn't exist (thread-safe, single-flight)
- **MIME type detection** — resolves content type from file extension using `MimeTypeMap`
- **Streaming uploads/downloads** — uses `IS3BucketClient` for memory-efficient transfers
- **Thread-safe initialization** — concurrent `EnsureBucket` calls are deduplicated via `Interlocked.CompareExchange`

## File ID Format

```
s3://{basket}/{tenantId}/{fileName}
```

**Examples:**
- `s3://uploads/42/document.pdf`
- `s3://avatars/7/profile.png`
- `s3://backups/100/database.sql`

## CRUD Examples

### Upload from Stream

```csharp
using var stream = new MemoryStream(Encoding.UTF8.GetBytes("Hello, S3!"));
var result = await storage.UploadAsync(
    new UploadFileInput { FileName = "hello.txt", TenantId = 1 },
    stream, ct);

// File stored at: mybucket/uploads/1/hello.txt
// Content-Type: text/plain (auto-detected from extension)
```

### Upload Large Files

```csharp
// Streaming large files without loading into memory
await using var fs = new FileStream(@"C:\large\data.zip", new FileStreamOptions
{
    Mode = FileMode.Open,
    Access = FileAccess.Read,
    Share = FileShare.Read,
    Options = FileOptions.Asynchronous | FileOptions.SequentialScan
});

var result = await storage.UploadAsync(
    new UploadFileInput { FileName = "data.zip", TenantId = 5 },
    fs, ct);
```

### Download to Memory

```csharp
byte[]? downloaded = default;
await storage.DownloadAsync(result.Id.ToString(), async (stream, token) =>
{
    downloaded = await stream.ReadAllBytesAsync(token);
}, ct);
```

### Download to Disk

```csharp
await using var destination = new FileStream(@"C:\output\downloaded.pdf", FileMode.Create);
await storage.DownloadAsync(result.Id.ToString(), async (source, token) =>
    await source.CopyToAsync(destination, 1024 * 1024, token),  // 1 MB buffer
    ct);
```

### Get Metadata

```csharp
var metadata = await storage.GetMetadataAsync(result.Id.ToString(), ct);
if (metadata != null)
{
    Console.WriteLine($"Basket: {metadata.Basket}");       // uploads
    Console.WriteLine($"Tenant: {metadata.TenantId}");      // 42
    Console.WriteLine($"Name: {metadata.FileName}");        // document.pdf
    Console.WriteLine($"Type: {metadata.StorageType}");     // s3
}
```

`GetMetadataAsync` returns null for a missing file. Use `FileIdParser.TryParse` for offline parsing.

### Delete

```csharp
bool deleted = await storage.DeleteAsync(result.Id.ToString(), ct);
// HEAD before DELETE requires permission to read the object. A missing key returns false.
```

### Expiring links

Authorize the user first, then request a signed URL on the specific S3 provider.
Lifetimes range from one second to seven days. A missing object returns null.

```csharp
if (storage is IFileUrlProvider links)
{
    Uri? url = await links.TryGetDownloadUrlAsync(result.Id, TimeSpan.FromMinutes(5), ct);
}
```
