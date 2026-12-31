# Route files and parse identifiers

[← Sa.HybridFileStorage](Readme.md) · [Русский](Baskets-ru.md)

## Logical address

`FilePath` is an immutable value containing `Basket`, `TenantId` and `Path`. Store the value as fields
or persist its canonical string `basket/tenant/path`. A path carries no permissions. Binding it to
the current storage checks tenant policy. Each read resolves the current file again.

```csharp
var address = new FilePath("documents", 42, "reports/2026/report.pdf");
var file = storage.File(address);
string saved = file.Address.ToString(); // documents/42/reports/2026/report.pdf
if (FilePath.TryParse(saved, out var parsed))
    await storage.File(parsed).DownloadAsync(destination, ct);
```

Use decimal tenant IDs from 0 to 2147483647 without signs or leading zeros. An empty basket gives
`/0/file.txt`. The constructor normalizes backslashes. Parsing requires forward slashes.
Empty segments, dot segments and provider URIs are invalid. `Parse` throws `FormatException` on malformed text.
`default(FilePath)` cannot be bound. Reuse `file.Address` in memory to avoid formatting and parsing.

Path lookup requires listing support from each provider in the basket. If multiple keys match,
use `SearchStreamAsync` to select a `FileId` for direct access. A move changes the address.
An overwrite can change the content behind an existing address.

## Relative paths and chained folders

`File` selects a file and `Folder` selects a folder. Both accept one or more path segments
relative to the current folder as a string. Calling `Folder` does not create a directory on disk.

```csharp
var docs = storage.GetBasket("documents").ForTenant(42);
var file = docs.File("reports/2026/report.pdf");
var year = docs.Folder("reports/2026");
var nested = docs.Folder("reports").Folder("2026");

await file.UploadAsync(source, ct);
await year.File("report.pdf").DownloadAsync(destination, ct);
await foreach (var entry in nested.EnumerateFilesAsync(ct))
    Console.WriteLine(entry.FileId);
```

Here `year == nested` and `file == nested.File("report.pdf")`. Reuse `year` when working
with several files in that folder. For a single known file, use `docs.File(...)` directly.

## Allocations and equality

`FileBasket`, `FolderReference` and `FileReference` are readonly structs. In the default
MultiTenant mode without an Access session, creating references from existing normalized
strings and binding an address do not allocate on the managed heap.

```csharp
var docs = storage.GetBasket("documents").ForTenant(42);
var file = docs.File("reports/2026/report.pdf");
FilePath address = file.Address;
var same = storage.File(address);
```

When the complete path is available, pass it to `File` in one call.
`docs.Folder("reports").File("2026/report.pdf")` creates a combined path string.
Normalizing backslashes, parsing and formatting addresses can also create strings.
I/O and Access session checks have separate costs.

Use `==` or `Equals` to compare references. Equality includes the storage instance, tenant,
case-sensitive basket name and case-sensitive path. Here `file == same`. Compare
`file.Address` across different storage instances.
Obtain values through the storage API. Operations on uninitialized `default` values
throw `InvalidOperationException`. For an optional file use `FileReference?` and check `HasValue`.

## Virtual Folders (Baskets) Concept

**Sa.HybridFileStorage** operates on the idea of **virtual folders** — called **baskets**. A basket is a logical, string-named scope that sits above physical storage backends. From your application's perspective, you work with simple folder names like `"drafts"`, `"documents"`, or `"archive"`. Behind each basket name lies a storage provider (or a list of providers) that organise data differently.

### How baskets map to storage

Each basket is backed by one or more `IFileStorage` providers. The same basket name can be served by different physical systems, and you can combine multiple providers for redundancy or tiered storage:

| Basket name | Physical backend | Organisation | Example File ID |
|-------------|-------------------|--------------|-----------------|
| `drafts` | **FileSystem** (`fs://`) | Plain directory tree on disk | `fs://drafts/42/notes.txt` |
| `documents` | **PostgreSQL** (`pg://`) | Relational table with tenant partitions | `pg://documents/42/contract.pdf` |
| `archive` | **S3 / MinIO** (`s3://`) | Cloud bucket with flat namespace | `s3://archive/42/old-report.zip` |

### Configuring baskets to backends

Each provider binds to exactly one basket, set through its own options. Every provider registers
itself with its own `Add...` method and is picked up by the container automatically:

```csharp
// Basket "drafts" → local filesystem. Registers its own IFileStorage; the root and the file
// I/O live on a temp folder registered under the same name.
builder.Services.AddSaFileSystemFileStorage("drafts", b => b
    .Options(ob => ob.Configure(x => x.Basket = "drafts"))
    .TempFolder(tb => tb.Options(ob => ob.Configure(folder =>
        folder.RootPath = @"C:\data\drafts"))));

// Basket "documents" → PostgreSQL with auto-partitioning. The shared data source comes from
// AddNpgsqlDataSource(...) unless the storage pins its own. One key per storage, and each keyed
// storage owns its table (plus its own migration and retention schedules).
builder.Services.AddSaPostgreSqlFileStorage("documents", b => b
    .Options(ob => ob.Configure(x =>
    {
        x.Basket = "documents";
        x.TableName = "documents_files";
    })));

// Basket "archive" → S3 cloud storage. The call registers the storage's own bucket client.
builder.Services.AddSaS3FileStorage(o => o.Options(ob => ob.Configure(x =>
{
    x.Endpoint = "http://minio:9000";
    x.AccessKey = "ROOTUSER";
    x.SecretKey = "ChangeMe123";
    x.Bucket = "company-archive";
    x.Basket = "archive";
})));

// Build the hybrid container once: it picks up every IFileStorage registered above.
builder.Services.AddSaHybridFileStorage(cfg => cfg.AddLogging());
```

Every `Add...` call registers one storage, and the container collects all of them, so several
baskets (and several storages in one basket) can be wired before a single `AddSaHybridFileStorage`
call. `ConfigureStorage` is only needed for a custom `IFileStorage` implementation.

```csharp
var drafts = storage.GetBasket("drafts").ForTenant(42);
var archive = storage.GetBasket("archive").ForTenant(42);
var file = drafts.File("notes.txt");
await file.UploadAsync(stream, ct);
await file.DownloadAsync(destination, ct);
await file.CopyToAsync(archive, ct);
```

## File ID Format

All files are identified using a unified URI-like format:

```
{storageType}://{basket}/{tenantId}/{path}
```

Each storage provider adds its own path depth:

| Provider | File ID Example | Path Structure |
|----------|----------------|----------------|
| **In-Memory** | `mem://share/42/document.pdf` | `{basket}/{tenantId}/{fileName}` |
| **File System** | `fs://documents/100/report.xlsx` | `{basket}/{tenantId}/{fileName}` |
| **S3** | `s3://uploads/7/invoice.csv` | `{basket}/{tenantId}/{fileName}` |
| **PostgreSQL** | `pg://files/12/photo.jpg` | `{basket}/{tenantId}/{fileName}` |


### Parsing File IDs

Use the static `FileIdParser` utility:

```csharp
if (FileIdParser.TryParse("pg://files/42/report.pdf", out var basket, out var tenantId, out var timestamp, out var fileName))
{
    Console.WriteLine($"Basket={basket}, Tenant={tenantId}, TS={timestamp}, Name={fileName}");
    // Basket=files, Tenant=42, TS=0, Name=report.pdf
}

if (FileIdParser.TryParse(
    "fs://documents/100/2024/report.pdf",
    FileIdFormat.WithoutTimestamp,
    out _, out tenantId, out _, out var fullName))
{
    Console.WriteLine($"Tenant={tenantId}, Name={fullName}");   // Tenant=100, Name=2024/report.pdf
}
```
