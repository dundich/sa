# Sa.HybridFileStorage

[Русский](Readme-ru.md)

Hybrid file storage abstraction with automatic provider failover. Unifies multiple storage backends (FileSystem, S3, PostgreSQL) under a single resilient API — if one provider becomes unavailable, the system switches to another.

## Installation

```bash
dotnet add package Sa.HybridFileStorage
```

## Work with files and folders

Inject `IHybridFileStorage`. Build a reference from a basket, tenant and relative path.
The in-memory example below uses the default basket `share`.

```csharp
var docs = storage.GetBasket("share").ForTenant(42);
var file = docs.Folder("reports").File("report.pdf");
await file.UploadAsync(source, ct);
await file.DownloadAsync(destination, ct);

string saved = file.ToAddressString(); // share/42/reports/report.pdf
```

In another request, bind the saved [logical address](Baskets.md) to the current storage scope.

```csharp
var address = FilePath.Parse(saved);
var restored = storage.File(address);
var info = await restored.GetInfoAsync(ct);
await restored.DeleteAsync(ct);
```

`FilePath.Parse` keeps the original key. Read `address.BasketSpan` and `address.PathSpan`
without copying. `restored.ToAddressString()` returns the same string.
Use `address.PathMemory` for asynchronous APIs. Hybrid passes `FilePath` to every built-in
provider. When upgrading a custom provider, implement the
[new IFileStorage methods](Registration.md#custom-providers).

A path selects the current file. Multiple matches throw `InvalidOperationException`. Use a specific `FileId` to disambiguate.

[Examples of copy and move with progress](Operations.md#copy-and-move-with-progress)

`FileBasket`, `FolderReference` and `FileReference` are readonly structs. Reuse a bound reference
within its scope and pass `FilePath` between requests.
[How to avoid extra allocations](Baskets.md#allocations-and-equality).
With one InMemory provider and no interceptors, Access, locator or active telemetry,
[downloads to a preallocated buffer](Baskets.md#allocation-free-downloads) use 0 managed bytes after warm-up.
This also applies to [sequential callback reads](Baskets.md#inmemory-callback-reads)
with a cached delegate that completes synchronously without allocating.

## Test without external storage

From the repository root with the .NET 10 and 11 SDKs

```bash
dotnet run --project src/Samples/HybridFileStorage.Console
```

The sample stores files in process memory. To persist them, register a provider from the table below.

```csharp
using Sa.HybridFileStorage;

builder.Services.AddSaHybridFileStorage(h => h.AddSaInMemoryFileStorage());
```

Inject `IHybridFileStorage`. A basket is a logical destination that maps to one or more physical stores.

## Advanced access by FileId

Use the provider key when you need direct routing. Obtain it from an upload result or resolve a unique path.

```csharp
FileId id = await file.ResolveAsync(ct);
string key = id.ToString();
await storage.DownloadToAsync(FileId.Parse(key), destination, ct);
```

## Migrating to 0.23

Replace `result.FileId` with `result.Id`. For direct access, persist `result.Id.ToString()` and restore with
`FileId.Parse(key)`. PostgreSQL keys now omit the date. Use `FileIdFormat.WithTimestamp`
when migrating legacy PostgreSQL IDs. Use `LocalPath` for local paths and `DownloadUrl` for HTTP addresses.

The default mode is `MultiTenant`. For per-request isolation configure [tenants](Registration.md#tenants) with `StrictMultiTenant` and `ITenantContext`.

Inject any of the four interfaces below. They resolve to the same `IHybridFileStorage` instance within a scope.
Strict methods throw `FileNotFoundException` on a miss.

| Contract | Operations | On a miss |
|---|---|---|
| `IFileReader` | `DownloadAsync`, `TryDownloadAsync`, stream and memory helpers | `TryDownloadAsync` returns false |
| `IFileWriter` | `GetBasket`, uploads and deletion | `TryDeleteAsync` returns false |
| `IFileInfoProvider` | `GetInfoAsync`, `TryGetInfoAsync`, `ExistsAsync` | null or false for probes |
| `IFileCopier` | `CopyAsync`, `CopyToBasketAsync`, `MoveAsync`, batch copy and move | Batches capture individual failures |

`Try` preserves cancellation and provider failures when no provider answers. An unavailable route throws
`HybridFileStorageNoAvailableException`. The low-level `IFileStorage` and interceptors still use raw keys.
Check effective operations via `Capabilities`. The chain selects a `CreateNew` provider before opening
the stream. S3 now issues HEAD before DELETE and requires permission to check the object.

## Supported Storage Providers

| Provider | Package | Registration | Use Case |
|----------|---------|--------------|----------|
| **In-Memory** | `Sa.HybridFileStorage` | `AddSaInMemoryFileStorage()` | Testing, ephemeral scenarios |
| **File System** | `Sa.HybridFileStorage.FileSystem` | `AddSaFileSystemFileStorage(...)` | Local development, on-premise deployments |
| **S3 Compatible** | `Sa.HybridFileStorage.S3` | `AddSaS3FileStorage(...)` | Cloud storage (AWS S3, MinIO, etc.) |
| **PostgreSQL** | `Sa.HybridFileStorage.Postgres` | `AddSaPostgreSqlFileStorage(...)` | Database-embedded files, transactional consistency, partitioning |

Each method above works on both `IServiceCollection` and the builder inside `AddSaHybridFileStorage`.
For a custom `IFileStorage`, use `services.AddSaFileStorage<MyStorage>()` or
`h.AddStorage<MyStorage>()`. See [registration, options and keys](Registration.md#custom-providers).

Any provider can implement the optional interfaces in `Sa.HybridFileStorage.Providers`.
FileSystem, S3 and Postgres use Hybrid’s public API. [Provider contracts](Registration.md#provider-contracts).

The built-in providers also use public APIs of the underlying libraries. FileSystem uses
`ITempFolderTransfers`, S3 uses `IS3ObjectTransfers`, and Postgres checks pool identity with
`PgDataSourceResolver.SharesPool` and registers partitions with `AddSaPartitionRepository`.
Only test assemblies receive internal access.

## Guides

[Browse the guides on GitHub](https://github.com/dundich/Sa/tree/main/src/Libraries/Hybrid/Sa.HybridFileStorage)

- [Access sessions, folder permissions and usage](Registration.md#access-sessions)
- [Register providers with DI](Registration.md)
- [Route files and parse identifiers](Baskets.md)
- [Streaming folder contents and search](Operations.md#streaming-folder-contents)
- [Upload, retrieve and copy files](Operations.md)
- [Intercept writes or limit access](Policies.md)
- [Result types and errors](Reference.md)

## License

MIT
