# Sa.HybridFileStorage.Postgres

[Русский](Readme-ru.md)

PostgreSQL provider for `Sa.HybridFileStorage`. Stores metadata and bytes together per tenant by default. See [partition modes](Partitions.md) for monthly payload storage and independent content and metadata lifetimes with `FilePartitionMode.Indexed`.

Use a test database where the application can create tables. Verify one upload and download before scheduling cleanup.

## Installation

```powershell
dotnet add package Sa.HybridFileStorage.Postgres
```

This package depends on `Sa.Data.PostgreSql` and `Sa.Partitional.PostgreSql`.

## Quick Start

Registration is **keyed**: every call takes a registration key, and each key produces an
independent storage with its own options (its own `TableName`, retention and partition
settings), its own partitional module, and its own keyed `IFileStorage`. The same instance is
also aliased as an *unkeyed* `IFileStorage`, which is what the hybrid container collects into
the failover chain — several keyed storages are tried in registration order and the first
success ends the operation.

```csharp
using Sa.HybridFileStorage.Postgres;

// One storage per key, each owning its table.
builder.Services.AddSaPostgreSqlFileStorageChained("files", b => b
    .Options(ob => ob.Configure(o =>
    {
        o.TableName = "files";
        o.StorageType = "pg";
        o.Basket = "share";
        o.ExpireDays = 30;
        o.CleanupInterval = TimeSpan.FromMinutes(5);
    })))
    .AddDataSource(ds => ds
        .Options(ob => ob.Configure(o => o.ConnectionString =
            "Host=localhost;Database=mydb;Username=postgres;Password=password")));
```

**`TableName` is required and unique.** It has no default: every registration must name the table
it owns, and two registrations may not declare the same table — they would both run migration and
cleanup over one physical table, so the collision is rejected at startup.

When the data source is already registered by something else, skip the chaining overload — the
storage resolves it automatically (see [Reusing an NpgsqlDataSource](Registration.md#reusing-an-npgsqldatasource)):

```csharp
builder.Services.AddSaPostgreSqlFileStorage("binary", b => b
    .Options(ob => ob.Configure(o =>
    {
        o.TableName = "binary_data";
        o.SchemaName = "storage";
        o.Basket = "binary";
        o.PartitionByTenant = true;
    })));
```

Resolve a specific storage by key, or let the hybrid pipeline collect all of them:

```csharp
IFileStorage files  = sp.GetRequiredKeyedService<IFileStorage>("files");
IFileStorage binary = sp.GetRequiredKeyedService<IFileStorage>("binary");

// `sp.GetServices<IFileStorage>()` returns one instance per registration,
// in registration order — the order the hybrid failover chain tries them.
```

With Access, tenant isolation or tenant management enabled, resolve only the Hybrid facade. Stable keys require a new table. See [migration](Partitions.md).

## Guides

[Browse the guides on GitHub](https://github.com/dundich/Sa/tree/main/src/Libraries/Hybrid/Sa.HybridFileStorage.Postgres)

- [Reuse a connection and choose a schema](Registration.md)
- [Read and write streams](Operations.md)
- [Manage partitions and retention](Partitions.md)

## License

MIT
