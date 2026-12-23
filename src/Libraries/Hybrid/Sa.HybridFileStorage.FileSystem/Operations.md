# Upload, download and delete files

[← Sa.HybridFileStorage.FileSystem](Readme.md) · [Русский](Operations-ru.md)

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
await storage.DownloadAsync(result.FileId, async (stream, token) =>
{
    downloaded = await stream.ReadAllBytesAsync(token);
}, ct);
```

### Download to Disk

```csharp
using var destination = new FileStream(@"C:\output\downloaded.pdf", FileMode.Create);
await storage.DownloadAsync(result.FileId, async (source, token) =>
    await source.CopyToAsync(destination, 81920, token),
    ct);
```

### Delete

```csharp
var deleted = await storage.DeleteAsync(result.FileId, ct);
// true  — a file existed and was removed
// false — no file there, or a transient failure survived the temp folder's retries
```

### Get Metadata

```csharp
var metadata = await storage.GetMetadataAsync(result.FileId, ct);
if (metadata != null)
{
    Console.WriteLine($"Basket: {metadata.Basket}");
    Console.WriteLine($"Tenant: {metadata.TenantId}");
    Console.WriteLine($"Name: {metadata.FileName}");
    Console.WriteLine($"Type: {metadata.StorageType}");
}
```

`GetMetadataAsync` parses and shapes the File ID, like the S3 and Postgres providers: it answers for
any well-formed ID this storage owns without probing the disk (only the in-memory provider checks
that the entry exists). `DownloadAsync` / `DeleteAsync` are the calls that report a missing file, and
`Basket` in the result is always the configured basket.
