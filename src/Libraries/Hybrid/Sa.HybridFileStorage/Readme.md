# Sa.HybridFileStorage

[Русский](Readme-ru.md)

Hybrid file storage abstraction with automatic provider failover. Unifies multiple storage backends (FileSystem, S3, PostgreSQL) under a single resilient API — if one provider becomes unavailable, the system switches to another.

## Installation

```bash
dotnet add package Sa.HybridFileStorage
```

## Test without external storage

From the repository root with the .NET 10 SDK

```bash
dotnet run --project src/Samples/HybridFileStorage.Console
```

The sample stores files in process memory. To persist them, register a provider from the table below.

```csharp
using Sa.HybridFileStorage;

builder.Services.AddSaHybridFileStorage(storage =>
{
    storage.ConfigureStorage((_, options) => options.AddStorage(new InMemoryFileStorage()));
});
```

Inject `IHybridFileStorage`. Keep the ID returned by upload for subsequent reads. A basket is a logical destination that maps to one or more physical stores.

## Supported Storage Providers

| Provider | Package | Registration | Use Case |
|----------|---------|--------------|----------|
| **In-Memory** | `Sa.HybridFileStorage` | `AddSaInMemoryFileStorage()` | Testing, ephemeral scenarios |
| **File System** | `Sa.HybridFileStorage.FileSystem` | `AddSaFileSystemFileStorage(...)` | Local development, on-premise deployments |
| **S3 Compatible** | `Sa.HybridFileStorage.S3` | `AddSaS3FileStorage(...)` | Cloud storage (AWS S3, MinIO, etc.) |
| **PostgreSQL** | `Sa.HybridFileStorage.Postgres` | `AddSaPostgreSqlFileStorage(...)` | Database-embedded files, transactional consistency, partitioning |

> Each provider's `Add...` method registers an `IFileStorage`, and the hybrid container picks every
> registered `IFileStorage` up automatically. The provider classes themselves are internal — construct
> them through their `Add...` method, not with `new`.

## Guides

[Browse the guides on GitHub](https://github.com/dundich/Sa/tree/main/src/Libraries/Hybrid/Sa.HybridFileStorage)

- [Register providers with DI](Registration.md)
- [Route files and parse identifiers](Baskets.md)
- [Upload, retrieve and copy files](Operations.md)
- [Intercept writes or limit access](Policies.md)
- [Result types and errors](Reference.md)

## License

MIT
