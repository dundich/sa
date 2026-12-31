# Upload, retrieve and copy files

[← Sa.HybridFileStorage](Readme.md) · [Русский](Operations-ru.md)

## File and folder references

```csharp
var docs = storage.GetBasket("documents").ForTenant(42);
var archive = storage.GetBasket("archive").ForTenant(42);
var reports = docs.Folder("reports");
var file = reports.File("annual.pdf");

await file.UploadAsync(source, ct);
FilePath address = file.Address;
var info = await file.GetInfoAsync(ct);
await storage.File(address).DownloadAsync(destination, ct);

var copy = await file.CopyToAsync(archive, ct);
var moved = await file.MoveToAsync(docs.File("sent/annual.pdf"), ct);

var sent = docs.Folder("sent");
IAsyncEnumerable<FileId> ids = sent.ListAsync(ct);
var options = new BatchOptions { MaxDegreeOfParallelism = 4 };
var result = await sent.CopyToAsync(archive.Folder("2026"), options, ct);
result.ThrowIfHasErrors();
```

References are lazy and expose `Basket` and `Path`. Use `docs.Folder()` for the tenant root
and `reports.Folder("2026")` for a subfolder. `FileBasket` also accepts relative paths
in `UploadAsync`, `DownloadAsync`, `GetInfoAsync`, `ExistsAsync` and `DeleteAsync`.
Paths cannot contain empty segments, `.` or `..`.

A reference keeps its path after a move. A future upload can reuse that path.
Keep `StorageResult.Id` or call `await file.ResolveAsync(ct)` before moving to obtain the exact key.
For missing paths `ExistsAsync` returns false, while reading, deleting and resolving throw
`FileNotFoundException`. If multiple keys match,
select a key from `SearchStreamAsync` and use the storage methods that accept `FileId`.

Pass a basket to `CopyToAsync` or `MoveToAsync` to preserve the entire relative path.
Pass a target file reference to rename it. Both scopes must come from the same storage
instance. Folder transfers preserve nested paths. Supply `IProgress<int>` for one file
or `BatchOptions` for a folder before the cancellation token.

## Location hints and expiry

For direct access use `StorageResult.Id`. Upload, copy and move may also return the destination's
`Locator`, `ExpiresAt` and `MetadataExpiresAt`. All three are optional. Pass the locator back unchanged.

```csharp
var id = await docs.File("sent/annual.pdf").ResolveAsync(ct);
var copy = await storage.CopyAsync(id, "archive", ct);
var hints = new DownloadOptions { Locator = copy.Locator };
await storage.DownloadToAsync(copy.Id, hints, destination, ct);
var current = await storage.GetInfoAsync(copy.Id, hints, ct);
```

`FileLocator.Key`, `DataPartition` and `MetadataPartition` are opaque. A provider implementing
`IFileLocatorSource` must check ownership and the current version. A stale or unsupported hint falls
back to the same FileId. Use the ETag for conditional operations.

While expired metadata is retained, `GetInfoAsync` returns `IsExpired = true`. `ExistsAsync` and
`TryDownloadAsync` return false. Strict downloads and copies throw `FileExpiredException`, a
`FileNotFoundException` with a UTC `ExpiresAt`. After metadata cleanup the usual missing-file rules
apply. A past cleanup deadline alone does not establish expiry.

## Streaming transfers

Use `CopyStreamAsync` or `MoveStreamAsync` for large folders. To transfer selected IDs use
`storage.CopyStreamAsync(ids, "archive", options, ct)` or `MoveStreamAsync` with
`IAsyncEnumerable<FileId>`. Neither path collects the whole input or all results.

```csharp
var source = storage.GetBasket("documents").Folder("reports");
var target = storage.GetBasket("archive").Folder("2026");
var options = new TransferOptions
{
    MaxDegreeOfParallelism = 4,
    BufferCapacity = 16,
    OperationTimeout = TimeSpan.FromMinutes(2),
    ConflictPolicy = ConflictPolicy.Overwrite,
    Progress = new Progress<TransferProgress>(p =>
        Console.WriteLine($"{p.CompletedFiles} files, {p.BytesPerSecond:F0} B/s, {p.Percent:F1}%"))
};

await foreach (var item in source.CopyStreamAsync(target, options, ct))
{
    if (item.Error != null) Console.WriteLine($"{item.FileId} {item.Error.Message}");
    else if (!item.Skipped) Console.WriteLine(item.Destination!.Id);
}
```

At most `MaxDegreeOfParallelism` transfers run concurrently. Up to `BufferCapacity`
outcomes wait for the consumer in completion order. Breaking cancels and joins workers.
Committed changes remain. With `ContinueOnError = false` in-flight work may still complete.
Item failures appear in `Error`. Enumeration failures and cancellation terminate the stream.

For duplicate detection before writing use `await source.CopyToAsync(target, options, ct)`
or `MoveToAsync`. These collect keys and outcomes. In streaming mode duplicate targets are
processed independently and concurrent overwrites have no guaranteed winner.
`Summary.Total` includes the whole input, `Processed` counts finished attempts and `Skipped`
includes policy skips and unstarted work. Summary bytes cover successful transfers with
`TransferOptions`. Legacy `BatchOptions` do not measure bytes. Progress reports average
speed, throttled to 250 ms by default. Streaming totals and percentage can be null until
completion. Native transfers report logical file size after the provider responds.

### Files, ranges and source protection

```csharp
var file = source.File("annual.pdf");
FileId key = await file.ResolveAsync(ct);
await file.DownloadRangeAsync(0, 4096, output, ct);
await storage.DownloadRangeAsync(key, 4096, 4096, output, ct);

TransferResult copy = await storage.CopyAsync(key, "archive", options, ct);
var strict = options with { RequireUnchangedSource = true, ConflictPolicy = ConflictPolicy.Fail };
TransferResult moved = await file.MoveToAsync(target.File("signed.pdf"), strict, ct);
```

Ranges use zero-based offsets and stop at EOF. The destination stays open. Access checks
the whole file size. Native requests charge the range consumed. Interceptors and providers
without range support use the normal read pipeline, which may also charge skipped bytes
and require staging the entire file.

`Overwrite` follows destination policy by default. `Fail`, `Skip` and `Rename` require
a single atomic CreateNew provider (InMemory, PostgreSQL, filesystem or S3 with conditional writes).
Skip preserves the source and sets `Skipped`. Rename retries once with a unique suffix.
Access CreateOnly always prevents overwrites.

Native transfers require an unambiguous route without interceptors. See [Access examples](Registration.md).
InMemory shares immutable payloads. PostgreSQL uses one transaction on the same data source
instance. Access uses staged filesystem copies and same-volume renames. S3 Access uses CopyObject
on the same endpoint and multipart copy with ETag above 5 GiB. S3 moves delete
the source separately. `RequireUnchangedSource = true` requires atomic source movement
(InMemory, supported PostgreSQL routes and filesystem renames through Access). Unsupported guarantees throw
`NotSupportedException` before writing. Otherwise exclude concurrent writers. If deletion
fails after commit, recover the destination from `exception.Data["Destination"]` as a
`StorageResult`.

## Streaming folder contents

All enumeration uses `IAsyncEnumerable`. Reading starts on the first step of `await foreach`.
Pass a cancellation token or use `break` to stop early.

| `FolderReference` method | Result |
|---|---|
| `EnumerateFilesAsync(ct)` | Direct files |
| `EnumerateFoldersAsync(ct)` | Immediate subfolders |
| `EnumerateEntriesAsync(ct)` | Direct files and subfolders |
| `SearchStreamAsync("*.pdf", ct)` | Recursive file name search |
| `EnumeratePagesAsync(query, ct)` | Pages of the selected `FolderView`, default `Entries` |
| `ListAsync(ct)` | Recursive stream of `FileId` values |

```csharp
var reports = access.ForTenant(42).GetBasket("documents").Folder("reports");

await foreach (var entry in reports.EnumerateEntriesAsync(ct))
    Console.WriteLine($"{entry.Kind} {entry.Path} {entry.Length}");

await foreach (var entry in reports.SearchStreamAsync("*.pdf", ct))
    Console.WriteLine(entry.FileId);

var query = new FolderQuery
{
    View = FolderView.RecursiveFiles,
    Pattern = "*.pdf",
    MaxBytes = 10 * 1024 * 1024,
    PageSize = 25,
    IncludeTotalCount = false
};

var first = await reports.EnumeratePagesAsync(query, ct).FirstOrDefaultAsync(ct);
if (first?.ContinuationToken is { } token)
{
    var nextQuery = query with { ContinuationToken = token };
    var second = await reports.EnumeratePagesAsync(nextQuery, ct).FirstAsync(ct);
    foreach (var item in second.Items)
        Console.WriteLine($"{item.Path} {item.Length} {item.LastModifiedAt} {item.ETag}");
}
```

An ordinary `IHybridFileStorage` can also supply the basket. Use
`await reports.ListAsync(ct).ToListAsync(ct)` to collect the keys explicitly.
Folder transfers snapshot the keys before writing to check for conflicts and report progress.

The first four methods also accept `FolderQuery` and select the view themselves.
`Pattern` matches leaf names case-insensitively with `*` and `?`. `MinBytes` and `MaxBytes`
are inclusive. `ModifiedFrom` is inclusive and `ModifiedBefore` is exclusive. `ContentType`
is case-insensitive. Unknown values fail the corresponding filter. Paths are basket-relative.
Each folder appears once, with no key or metadata.
Different keys sharing the same path remain distinct files.

### Cursor settings and early release

`MetadataLevel.Basic` is the default. `None` hides details after filters and Access checks.
`Extended` enables additional provider requests. Maximum page size defaults to 1000.
Release unwanted continuations immediately after leaving the enumeration.

```csharp
services.AddSaHybridFileStorage(b => b.ConfigureCursors(new CursorOptions
{
    MaxPending = 64,
    MaxPageSize = 500,
    IdleTimeout = TimeSpan.FromMinutes(3)
}));

var query = new FolderQuery { Metadata = MetadataLevel.None, PageSize = 25 };
var first = await folder.EnumeratePagesAsync(query, ct).FirstOrDefaultAsync(ct);
if (first?.ContinuationToken is { } unused)
    await folder.ReleaseContinuationAsync(unused, ct);
```

### Pages and continuation

`PageSize` defaults to 100. `Offset` skips visible matches initially. `Limit` caps the
whole stream. Without `IncludeTotalCount` the reader requests a page and one visible
entry of lookahead. Continue with `await foreach` or pass `FolderPage.ContinuationToken`
in the original `FolderQuery` for a later call. The last token is null.
`NextOffset` starts a new scan that skips earlier results.

Each token is single-use. Advancing the same iterator also consumes the token. By default it lasts
two minutes from page delivery, including pauses inside a loop. Each facade or session
allows up to 128 pending continuations. Cursors live in process memory. Use the same
instance, tenant, basket, folder and query. Changed parameters, replay, expiry or another
instance raise `InvalidOperationException`. Restart enumeration after a process restart.
Pages are live. Gap-free continuation assumes unchanged keys and provider configuration.

Access charges one operation per started enumeration. Resuming in a separate call
costs a new operation. Names require `List` and metadata also requires `Read`.
Revocation and session expiry close pending continuations. Permissions, extensions
and size are checked before exposing names, deriving folders or counting matches.
A file size limit hides unknown lengths.

`TotalCount` defaults to null. `IncludeTotalCount = true` counts all visible matches before
`Offset` and `Limit`. An empty result then returns one empty page with the count. Exact
single-provider counts use a native counter where possible. Other counts require an
extra pass before the first page. Resuming reuses the computed count.

### Provider behavior

Results follow provider chain order and each provider's native order. Cursors retain
the position, batch remainder, next visible entry and names of previously emitted folders.

- Memory seeks to the prefix in its key index and counts unfiltered recursive ranges by index.
- PostgreSQL fetches at most 256 rows by keyset. SQL applies prefix, creation and modification time, size, depth and
  supported name filters. .NET verifies exact mask semantics. Folder scans can seek past
  an entire child prefix. Compatible file counts use `count(*)`. Connections are released
  between batches.
- Filesystem uses OS traversal order. A cursor can retain a directory handle until resumed
  or expired. Unrestricted shallow scans include empty directories. Metadata reads use stat.
- S3 sends `max-keys` up to 1000 and uses `delimiter=/` with `CommonPrefixes` for shallow scans.
  LIST supplies size, modification time and `ETag`. The default content type is inferred.
  `Metadata = MetadataLevel.Extended` or a `ContentType` filter requests headers through HEAD.
  Clients without `IS3ObjectListing` fall back to listing keys and separate metadata requests.

When Access hides parts of the tree, folders require a visible descendant. Rare patterns,
empty results, checking visibility or finding the next match may require scanning to the end.

Custom providers implement `IFileBrowser.EnumerateAsync`. Use `StorageScan.TenantId`,
`Prefix`, `MatchesPath` and `FetchSize`. Return `StorageCandidate` with the key and available
metadata. The shared reader applies the window after authorization. Never skip raw keys by `Offset`.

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

The default mode is `MultiTenant`. For per-request isolation configure [tenants](Registration.md#tenants) with `StrictMultiTenant` and `ITenantContext`.
Parse persisted IDs offline with `FileId.Parse(key)`. All providers preserve numeric directories. Use `FileIdFormat.WithTimestamp` explicitly for legacy PostgreSQL IDs.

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
Memory, PostgreSQL, built-in filesystem and S3 with conditional writes support it. Unsupported providers throw `NotSupportedException` before
reading the stream. Check `storage.Capabilities.HasFlag(StorageCapabilities.CreateNew)` for availability.
PostgreSQL and S3 support an explicit `ContentType`.

`CopyAsync(id, basket, ct)` retains tenant and name. `MoveAsync` copies and then deletes the source.
The destination may overwrite an existing file. Moves are non-atomic. Exclude concurrent writes
and use an unambiguous source. Check `SourceDeleted` on the result. If deletion throws,
including cancellation, recover the committed copy from `exception.Data["Destination"]`.

## Copy and move with progress

```csharp
var docs = storage.GetBasket("documents").ForTenant(42);
var archive = storage.GetBasket("archive").ForTenant(42);
var progress = new Progress<int>(percent => Console.WriteLine($"{percent}%"));

var copy = await docs.CopyAsync("drafts/report.pdf", "published/report.pdf", progress, ct);
var move = await docs.MoveAsync("published/report.pdf", "sent/report.pdf", progress, ct);

var options = new BatchOptions
{
    MaxDegreeOfParallelism = 4,
    Progress = new Progress<BatchOperationProgress>(p =>
        Console.WriteLine($"{p.PercentComplete:F1}% ({p.Completed}/{p.Total})  errors {p.Failed}"))
};

var batch = await docs.CopyFolderAsync("drafts", "review", options, ct);
batch.ThrowIfHasErrors();
var moved = await docs.MoveFolderAsync("review", archive, "2026", options, ct);
moved.ThrowIfHasErrors();
```

For one file, `IProgress<int>` reports whole percentages of bytes read.
Empty files and unknown lengths report only 0 and 100. The final 100 follows
a committed upload or, for a move, confirmed source deletion.

For folders and lists, `PercentComplete` counts completed files including failures.
Early termination can leave it below 100. Empty folders return an empty result without events.
`Progress<T>` dispatches asynchronously. Use the awaited result to determine success.

`docs.ListAsync("drafts", ct)` returns keys recursively. For a known list, use
`storage.CopyAsync(ids, "archive", options, ct)` or `storage.MoveAsync(ids, "archive", options, ct)`.
Both keep names and tenants. Paths are relative to the tenant root, represented by `""`.
Folder operations collect keys in memory and reject overlapping folders and duplicate
names ignoring case before transferring any files. Select an explicit `FileId` for
a versioned path. If deletion fails, check `error.Exception.Data["Destination"]`
on the corresponding entry in `Failed`.

Path operations require every source provider to implement `IFileBrowser` and advertise
`StorageCapabilities.List`. All built-in providers do. Listing folders on S3 requires permission to list keys.
Filesystem enumeration follows `ITempFolder` rules and skips links and inaccessible directories.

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
            Console.WriteLine($"{p.PercentComplete:F1}% {p.Completed}/{p.Total} — OK:{p.Succeeded} Fail:{p.Failed}");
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
| `Total` | `int` | Total input including skipped items |
| `HasErrors` | `bool` | Whether any operation failed |
| `ThrowIfHasErrors()` | `void` | Throws `BatchOperationException<T>` if failures occurred |

### BatchOptions

| Property | Description | Default |
|----------|-------------|---------|
| `MaxDegreeOfParallelism` | Concurrent operations | `4` |
| `ContinueOnError` | Keep going after individual failures | `true` |
| `OperationTimeout` | Per-operation timeout (`0` = infinite) | `0` |
| `Progress` | `IProgress<BatchOperationProgress>` reporter | `null` |
