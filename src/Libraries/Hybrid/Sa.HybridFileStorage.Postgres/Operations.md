# Read and write streams

[← Sa.HybridFileStorage.Postgres](Readme.md) · [Русский](Operations-ru.md)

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
pg://{basket}/{tenantId}/{fileName}
```

**Examples:**
- `pg://files/42/report.pdf`
- `pg://docs/7/invoice.csv`
- `pg://share/100/data.bin`

Uploads and server-side copies via `CopyToBasketAsync` use the same path for the
`path` column, extension and `FileId`. For example, both `/reports/x.txt` and
`\reports\x.txt` are stored as `reports/x.txt`. You can read the file immediately
using the returned ID. The provider rejects paths that normalize to an empty name or the source itself.

## CRUD Examples

### Upload from Stream

```csharp
using var stream = new MemoryStream(Encoding.UTF8.GetBytes("Hello, Postgres!"));
var result = await storage.UploadAsync(
    new UploadFileInput { FileName = "hello.txt", TenantId = 42 },
    stream, ct);

Console.WriteLine(result.Id.ToString());
// pg://files/42/hello.txt
```

### Upload Non-Seekable Stream

```csharp
await using var nonSeekable = CreateNonSeekableStream();

var result = await storage.UploadAsync(
    new UploadFileInput { FileName = "blob.dat", TenantId = 7 },
    nonSeekable, ct);
```

Npgsql requires the length in advance. Up to 1 MiB stays in memory. Larger streams
spill to a temporary file deleted on close. Set `MaxUploadSizeBytes` to cap total size.
Oversized uploads throw `InvalidOperationException` without inserting a row.

### Folder browsing

[Time filters, indexes and versions](Partitions.md)

### Download to Memory

```csharp
byte[]? downloaded = default;
await storage.DownloadAsync(result.Id.ToString(), async (stream, token) =>
{
    downloaded = await stream.ReadAllBytesAsync(token);
}, ct);
```

### Download Direct Processing

```csharp
await storage.DownloadAsync(result.Id.ToString(), async (stream, token) =>
{
    // Process stream directly — no intermediate buffering
    using var reader = new BinaryReader(stream);
    while (reader.ReadByte() is byte b)
    {
        // ...
    }
}, ct);
```

### Get Metadata

```csharp
var metadata = await storage.GetMetadataAsync(result.Id.ToString(), ct);
if (metadata != null)
{
    Console.WriteLine($"Basket: {metadata.Basket}");          // files
    Console.WriteLine($"Tenant: {metadata.TenantId}");        // 42
    Console.WriteLine($"Name:   {metadata.FileName}");        // hello.txt
    Console.WriteLine($"Type:   {metadata.StorageType}");     // pg
}
```

`null` means the row is gone (deleted, or never uploaded): the values come from the table, not from
parsing the file ID. A parsable ID alone is not a file.

The same holds before anything has been written at all: the table is created by the first upload or
by `EnsureAsync`, so a read that runs before either answers "not found" —
`DownloadAsync`/`DeleteAsync` return `false`, `GetMetadataAsync` returns `null` — instead of raising
`42P01`.

### Delete

```csharp
bool deleted = await storage.DeleteAsync(result.Id.ToString(), ct);
```

### Cross-tenant copies and moves with Access

`await access.CopyToTenantAsync(fileId, 100, "documents", ct)` uses `INSERT … SELECT`
within one database and role. The payload stays in PostgreSQL. Grant `Read` on the
source and `Write` or `CreateOnly` on the destination.

`await access.MoveToTenantAsync(fileId, 100, "documents", ct)` preserves the relative path.
On one PostgreSQL database the source delete and destination write commit together.
Prefer a shared `IPgDataSource` or `NpgsqlDataSource`. For separate pools the provider
verifies transaction lock visibility within the same database and matching roles.
[Example, permissions and budget accounting](../Sa.HybridFileStorage/Registration.md#postgresql-copies-and-moves-through-access).
