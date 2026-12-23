# Route files and parse identifiers

[← Sa.HybridFileStorage](Readme.md) · [Русский](Baskets-ru.md)

## Virtual Folders (Baskets) Concept

**Sa.HybridFileStorage** operates on the idea of **virtual folders** — called **baskets**. A basket is a logical, string-named scope that sits above physical storage backends. From your application's perspective, you work with simple folder names like `"drafts"`, `"documents"`, or `"archive"`. Behind each basket name lies a storage provider (or a list of providers) that organise data differently.

### How baskets map to storage

Each basket is backed by one or more `IFileStorage` providers. The same basket name can be served by different physical systems, and you can combine multiple providers for redundancy or tiered storage:

| Basket name | Physical backend | Organisation | Example File ID |
|-------------|-------------------|--------------|-----------------|
| `drafts` | **FileSystem** (`fs://`) | Plain directory tree on disk | `fs://drafts/42/notes.txt` |
| `documents` | **PostgreSQL** (`pg://`) | Relational table with date partitioning | `pg://documents/42/1751347200/contract.pdf` |
| `archive` | **S3 / MinIO** (`s3://`) | Cloud bucket with flat namespace | `s3://archive/42/old-report.zip` |

Behind every basket may hide **a single storage or a list of stores** — the hybrid layer manages failover transparently. You never need to know which physical system holds your file; you only reference it by its File ID.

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

Once configured, all CRUD operations use basket names — not provider specifics:

```csharp
// Upload to the "drafts" virtual folder — goes to the filesystem automatically
var result = await storage.UploadAsync("drafts", input, stream, ct);
// File ID: fs://drafts/42/my-notes.txt

// Download from "documents" — routed to PostgreSQL transparently
await storage.DownloadAsync(result.FileId, processStream, ct);

// Copy from "drafts" to "archive" — crosses FS → S3 boundary seamlessly
await storage.CopyToBasketAsync(result.FileId, "archive", ct: ct);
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
| **PostgreSQL** | `pg://files/12/1751347200/photo.jpg` | `{basket}/{tenantId}/{unixTimestamp}/{fileName}` |

> **Note:** PostgreSQL includes a Unix timestamp in the path because it partitions by date. Other providers omit the timestamp.

### Parsing File IDs

Use the static `FileIdParser` utility:

```csharp
if (FileIdParser.TryParse("pg://files/42/1751347200/report.pdf", out var basket, out var tenantId, out var timestamp, out var fileName))
{
    Console.WriteLine($"Basket={basket}, Tenant={tenantId}, TS={timestamp}, Name={fileName}");
    // Basket=files, Tenant=42, TS=1751347200, Name=report.pdf
}

// The parameterless layout is guessed: a numeric second segment is read as the Postgres
// timestamp. State the provider's layout when it is known — otherwise a filesystem name with a
// numeric directory (`fs://documents/100/2024/report.pdf`) loses that directory from `fileName`.
if (FileIdParser.TryParse(
    "fs://documents/100/2024/report.pdf",
    FileIdFormat.WithoutTimestamp,
    out _, out var tenantId, out _, out var fullName))
{
    Console.WriteLine($"Tenant={tenantId}, Name={fullName}");   // Tenant=100, Name=2024/report.pdf
}
```
