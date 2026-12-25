# Sa.HybridFileStorage

[Русский](Readme-ru.md)

Hybrid file storage abstraction with automatic provider failover. Unifies multiple storage backends (FileSystem, S3, PostgreSQL) under a single resilient API — if one provider becomes unavailable, the system switches to another.

## Installation

```bash
dotnet add package Sa.HybridFileStorage
```

## Migrating to 0.23

Replace `result.FileId` with `result.Id`. Persist `result.Id.ToString()` and restore with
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

Use `FileBasket.File` or `FileBasket.Folder` for a path. Keep the upload result’s `Id` to address the exact key.

```csharp
var docs = storage.GetBasket("docs").ForTenant(42);
var file = docs.Folder("reports").File("report.pdf");
var uploaded = await file.UploadAsync(source, ct);
var id = FileId.Parse(uploaded.Id.ToString());
await storage.DownloadToAsync(id, destination, ct);
bool deleted = await storage.TryDeleteAsync(id, ct);
```

[Examples of copy and move with progress](Operations.md#copy-and-move-with-progress)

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

Inject `IHybridFileStorage`. Keep the ID returned by upload for subsequent reads. A basket is a logical destination that maps to one or more physical stores.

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
