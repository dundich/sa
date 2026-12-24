# Read and write streams

[← Sa.HybridFileStorage.Postgres](Readme.md) · [Русский](Operations-ru.md)

## File ID Format

```
pg://{basket}/{tenantId}/{unixTimestamp}/{fileName}
```

**Examples:**
- `pg://files/42/1751347200/report.pdf`
- `pg://docs/7/1751347200/invoice.csv`
- `pg://share/100/1751347200/data.bin`

> The timestamp is the Unix epoch seconds of the upload date (UTC midnight). It determines which partition the row belongs to.

## CRUD Examples

### Upload from Stream

```csharp
using var stream = new MemoryStream(Encoding.UTF8.GetBytes("Hello, Postgres!"));
var result = await storage.UploadAsync(
    new UploadFileInput { FileName = "hello.txt", TenantId = 42 },
    stream, ct);

Console.WriteLine(result.Id.ToString());
// pg://files/42/1751347200/hello.txt
// (timestamp = today's UTC midnight as Unix seconds)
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

A recursive query seeks past each child prefix and fetches up to 256 folders at once.
For large tables compare `EXPLAIN (ANALYZE, BUFFERS)` with these optional indexes
matching name and key ordering. Substitute the configured table name and consider
index maintenance costs before installing them.

```sql
CREATE INDEX ON public.files (tenant_id, basket, name COLLATE "C");
CREATE INDEX ON public.files (tenant_id, basket, id COLLATE "C");
```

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
by the migration schedule, so a read that runs before either answers "not found" —
`DownloadAsync`/`DeleteAsync` return `false`, `GetMetadataAsync` returns `null` — instead of raising
`42P01`.

### Delete

```csharp
bool deleted = await storage.DeleteAsync(result.Id.ToString(), ct);
// Parses tenantId and timestamp from File ID for targeted DELETE
```
