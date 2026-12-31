# Upload, download and delete files

[← Sa.HybridFileStorage.FileSystem](Readme.md) · [Русский](Operations-ru.md)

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

## File ID Format

```
fs://{basket}/{tenantId}/{fileName}
```

**Examples:**
- `fs://documents/42/report.pdf`
- `fs://uploads/7/avatar.png`
- `fs://share/100/data.bin`
- `fs://share/7/sub/dir/file.txt` — a nested `FileName` keeps its directories

> Note: leading separators in `FileName` are stripped, backslashes are treated as separators, and a
> File ID always uses `/` — nested names read the same on every OS. On disk the layout mirrors the
> ID (`{RootPath}/{basket}/{tenantId}/{fileName}`).

## CRUD Examples

`storage` below is the registered `IFileStorage`; `hybridStorage` is `IHybridFileStorage` from the
core package.

```csharp
var storage = sp.GetRequiredService<IFileStorage>();
// several storages in one host: sp.GetRequiredKeyedService<IFileStorage>("documents")
```

### Upload from Stream

```csharp
using var stream = new MemoryStream(Encoding.UTF8.GetBytes("Hello, world!"));
var result = await storage.UploadAsync(
    new UploadFileInput { FileName = "hello.txt", TenantId = 1 },
    stream, ct);

// File created at: {RootPath}/documents/1/hello.txt
// File ID: fs://documents/1/hello.txt
```

### Upload from File

Use `CopyFromFileAsync` from `Sa.HybridFileStorage` core:

```csharp
var result = await hybridStorage.CopyFromFileAsync(
    filePath: @"C:\temp\large-video.mp4",
    basket: "media",
    input: new UploadFileInput { FileName = "video.mp4", TenantId = 5 },
    bufferSize: 1024 * 1024,  // 1 MB buffer for large files
    ct: ct);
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
using var destination = new FileStream(@"C:\output\downloaded.pdf", FileMode.Create);
await storage.DownloadAsync(result.Id.ToString(), async (source, token) =>
    await source.CopyToAsync(destination, 81920, token),
    ct);
```

### Delete

```csharp
var deleted = await storage.DeleteAsync(result.Id.ToString(), ct);
// true  — a file existed and was removed
// false — no file there. Errors propagate after retries.
```

### Get Metadata

```csharp
var metadata = await storage.GetMetadataAsync(result.Id.ToString(), ct);
if (metadata != null)
{
    Console.WriteLine($"Basket: {metadata.Basket}");
    Console.WriteLine($"Tenant: {metadata.TenantId}");
    Console.WriteLine($"Name: {metadata.FileName}");
    Console.WriteLine($"Type: {metadata.StorageType}");
}
```

`GetMetadataAsync` returns null for a missing file. Use `FileIdParser.TryParse` for offline parsing.

## Access transfers

The built-in TempFolder uses an OS copy into a sibling staging file and publishes it by rename.
Names matching `.sa-<32 hex digits>.tmp` are reserved. Cancellation is checked before publication.
The OS copy itself may continue until it returns. A move uses a single same-volume rename.
Cross-volume moves and unsupported OS operations fail. `CreateOnly` uses OS no-replace semantics.

The provider checks paths, links, source size and modification time. Validation and publication
are serialized with library writes in this process. Use a private root without external writers.
Replacements with identical size and modification time are indistinguishable.

[FileId and limits example](../Sa.HybridFileStorage/Registration.md)
