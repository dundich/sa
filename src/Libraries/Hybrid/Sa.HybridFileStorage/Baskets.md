# Route files and parse identifiers

[← Sa.HybridFileStorage](Readme.md) · [Русский](Baskets-ru.md)

## Logical address

`FilePath` is an immutable value containing `Basket`, `TenantId` and `Path`. Store the value as fields
or persist its canonical string `basket/tenant/path`. A path carries no permissions. Binding it to
the current storage checks tenant policy. Each read resolves the current file again.

```csharp
var address = new FilePath("documents", 42, "reports/2026/report.pdf");
var file = storage.File(address);
string saved = file.ToAddressString(); // documents/42/reports/2026/report.pdf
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

## Parsing without copying

For a canonical key, `Parse` and successful `TryParse` retain the input string and component offsets.
Use `BasketSpan` and `PathSpan` to read characters without allocating substrings.
The built-in storage checks the tenant when binding the address.

```csharp
string key = "documents/42/reports/2026/report.pdf";
FilePath parsed = FilePath.Parse(key);
bool isReport = parsed.BasketSpan.SequenceEqual("documents")
    && parsed.PathSpan.StartsWith("reports/", StringComparison.Ordinal);

FileReference bound = storage.File(parsed);
string savedAgain = bound.ToAddressString();
System.Diagnostics.Debug.Assert(object.ReferenceEquals(key, savedAgain));
```

In default MultiTenant mode without an Access session, this round trip allocates 0 bytes
on the managed heap. `parsed.ToString()` and `bound.Address.ToString()` also return the original
string. The address and reference keep that string alive. Across awaits, keep the `FilePath`
value and obtain spans where you need them.

Reading `parsed.Basket`, `parsed.Path`, `bound.Path` or `bound.Basket` can allocate substrings
on each access. Third-party implementations of
`IHybridFileStorage` may require strings when binding. JSON retains the three original
properties `Basket`, `TenantId` and `Path`, excluding the span views.

### Provider paths

`FilePath.PathMemory` retains a slice of the source string across `await`. A provider using
`FileId.FromPath` retains the address in `FileId.Address`. Parsing an exact ID leaves it null.

| Provider | Key handling |
|---|---|
| InMemory | Builds a lookup key in a stack buffer up to 512 characters and rents larger buffers from a pool. Writes store a string key. |
| FileSystem | Passes the canonical key to the file API. Name and symlink checks remain in place. The filesystem layer builds an absolute path. |
| S3 | Passes the original canonical string to the client as the object key. |
| PostgreSQL | Binds the relative path to Npgsql as `ReadOnlyMemory<char>`. |

A folder chain joins the relative path when executing the operation. Without an original key,
S3 and FileSystem also need a full address string. Access checks, string interceptors, unique
names, metadata, streams and I/O can still allocate.

With a registered InMemory basket and no Access session, warmed `ExistsAsync` hits and
misses use 0 managed bytes. Before passing `FilePath` through the provider pipeline a lookup
used 1,200 bytes via a parsed key or 1,096 bytes via a basket.

### Allocation-free downloads

Allocate the destination once with enough capacity for the entire file. When reusing the
stream, truncate it before writing the next file.

```csharp
var file = storage.File(FilePath.Parse("share/42/reports/2026/report.pdf"));
using var output = new MemoryStream(capacity: 128 * 1024);
output.SetLength(0);
await file.DownloadAsync(output, ct);
output.Position = 0;
```

With a single matching provider, Hybrid delivers the data without the general retry loop.
Tenant and basket checks still apply. Multiple matching providers, Access, interceptors,
active telemetry or a supplied locator select the general pipeline.

After warm-up, InMemory writes synchronously to `Stream.Null` or a writable `MemoryStream`
with sufficient capacity using 0 managed bytes. Downloads start at the current position
and leave the stream open. Growing the buffer, subclasses of `MemoryStream`, and custom streams
can allocate. Public `ResolveAsync()` still returns `Task<FileId>`.
A download needs no separate resolution call.

### InMemory callback reads

Under the same conditions, sequential `DownloadAsync` and `TryDownloadAsync` calls with
a cached delegate use 0 managed bytes after warm-up when the callback completes synchronously
and allocates nothing itself. For example, check the first byte of a PDF.

```csharp
await storage.DownloadAsync(id, static (stream, token) =>
{
    token.ThrowIfCancellationRequested();
    if (stream.ReadByte() != '%') throw new InvalidDataException();
    return Task.CompletedTask;
}, ct);
```

The stream is borrowed only until the callback completes. It is read-only, supports seeking
and starts at position 0. Do not retain it or depend on a concrete `MemoryStream` type.
Finish all stream operations before returning from the callback.

The first read creates a stream. Each file version keeps at most one idle reader.
Concurrent or nested calls have independent positions and may allocate another reader.
On completion, including cancellation or failure, the stream closes and releases its array
reference. It may reopen only for the same entry version. Copies and overwrites get their
own readers. Reads already in progress keep their original contents.

Measured on .NET 10 x64 Release with a three-byte file, one provider and tiered compilation
disabled. Median of seven alternating runs per build, each taking the median of seven
warmed batches of 20,000 calls. Allocations use the current thread counter.
Timings depend on machine load.

| Callback | Before, B | After, B | Before, ns | After, ns |
|---|---:|---:|---:|---:|
| `Task.CompletedTask` | 168 | 0 | 521 | 242 |
| `ReadByte()` via ID returned by upload | 168 | 0 | 538 | 244 |
| `ReadByte()` via pre-parsed ID | 168 | 0 | 356 | 172 |
| `CopyToAsync(Stream.Null)` | 168 | 0 | 607 | 279 |

### Download measurements

Compared with the version before the download optimization. One provider, three bytes,
.NET 10 x64 Release, tiered compilation disabled. Median of five alternating runs per build,
each taking the median of seven warmed batches. InMemory used 2,000 operations per batch
and the current thread allocation counter. FileSystem used 250 operations and the process
allocation counter to include asynchronous I/O. Timings depend on machine load.

| Scenario | Before, B | After, B | Before, ns | After, ns |
|---|---:|---:|---:|---:|
| InMemory, `Parse → File → DownloadAsync(Stream.Null)` | 1112 | 0 | 4192 | 1863 |
| InMemory, bound reference → `Stream.Null` | 1112 | 0 | 4638 | 1102 |
| InMemory, bound reference → `MemoryStream` | 1112 | 0 | 3591 | 1326 |
| InMemory, `DownloadToAsync` via ID returned by upload | 1040 | 0 | 1869 | 394 |
| InMemory, `DownloadToAsync` via pre-parsed ID | 1144 | 0 | 2906 | 209 |
| FileSystem, bound reference → `MemoryStream` | 10465 | 8961 | 164716 | 157921 |

### Round-trip measurements

`storage.File(FilePath.Parse(key)).ToAddressString()` on .NET 10 x64 Release without I/O.
Depth 4 uses `share/42/part1/part2/part3/report.pdf`. The previous version copied substrings.
The two builds ran in alternating order with tiered compilation disabled. Values are medians
of seven runs, each taking the median of seven batches of 20,000 operations after warm-up.
Timings depend on hardware and machine load.

| Depth | Before, bytes | After, bytes | Before, ns | After, ns |
|---:|---:|---:|---:|---:|
| 1 | 144 | 0 | 311 | 203 |
| 2 | 160 | 0 | 442 | 223 |
| 4 | 208 | 0 | 541 | 288 |
| 8 | 304 | 0 | 753 | 472 |
| 16 | 528 | 0 | 1270 | 969 |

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

`FileBasket`, `FolderReference` and `FileReference` are readonly structs. In MultiTenant mode
without an Access session, references keep up to four normalized fragments in an `InlineArray(4)`
without heap allocations. One argument occupies one slot even when it contains several names.
The root `Folder()` takes no slot. Adding a fifth fragment joins the previous four into a single
prefix string. This repeats whenever the buffer fills up.

```csharp
var docs = storage.GetBasket("documents").ForTenant(42);
var file = docs.Folder("reports").Folder("2026").File("report.pdf");

string relative = file.Path;                  // reports/2026/report.pdf
var same = docs.File(relative);

string key = file.ToAddressString();          // documents/42/reports/2026/report.pdf
FilePath address = FilePath.Parse(key);
var restored = storage.File(address);
```

For a reference created with `docs.File(relative)`, `Path` returns the original normalized string.
With several fragments, each read of `Path` or `Address` creates a relative path string.
Keep the result in a local for repeated use. `ToAddressString()` joins the fragments into
a full address in one allocation. For a reference bound from a parsed key, it returns that key directly.

Each fragment is validated immediately. Normalizing backslashes or trimming trailing
separators may create strings. Equality and hashing traverse fragments without joining them.
I/O and Access session checks have separate costs.

Use `==` or `Equals` to compare references. Equality includes the storage instance, tenant,
case-sensitive basket name and case-sensitive path. Here `file == same`. Compare
`file.Address` across different storage instances.
Obtain values through the storage API. Operations on uninitialized `default` values
throw `InvalidOperationException`. For an optional file use `FileReference?` and check `HasValue`.

### Sample measurements

.NET 10 x64 Release, existing basket, no I/O. Depth includes the file name. Depth 4 used
`Folder("part1").Folder("part2").Folder("part3").File("report.pdf")`. Times are medians
of three runs, each taking the median of seven batches of 20,000 operations after warm-up
with tiered compilation disabled. Results vary with hardware and name length.

| Depth | Chain, bytes | Chain and Path read, bytes | Chain, ns | Chain and Path read, ns |
|---:|---:|---:|---:|---:|
| 1 | 0 | 0 | 78 | 78 |
| 2 | 0 | 56 | 141 | 206 |
| 4 | 0 | 80 | 304 | 351 |
| 8 | 176 | 304 | 758 | 811 |
| 16 | 504 | 744 | 1527 | 1800 |

On x64 the buffer increased the size of each `FolderReference` and `FileReference` from 32 to
64 bytes. For repeated logical comparisons, obtain a `FilePath` once and compare that value.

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
