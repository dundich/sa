# Reuse a connection and choose a schema

[← Sa.HybridFileStorage.Postgres](Readme.md) · [Русский](Registration-ru.md)

## Reusing an NpgsqlDataSource

A chained `AddDataSource(...)` is optional. When no data source is configured for the storage,
it resolves one in this order:

1. a keyed `IPgDataSource` under this registration's module key (the chained `AddDataSource`);
2. the default (unkeyed) `IPgDataSource`, if `AddSaPostgreSqlDataSource(...)` was called;
3. an `NpgsqlDataSource` already registered in the container — e.g. via
   `Npgsql.DependencyInjection`'s `AddNpgsqlDataSource(...)` or
   `services.AddSingleton<NpgsqlDataSource>(...)` — wrapped so it **reuses the same connection
   pool** and is never disposed by the storage.

```csharp
// The app already owns a pool; the storage rides on it — no connection string here at all.
builder.Services.AddNpgsqlDataSource("Host=db.internal;Database=mydb;Username=u;Password=p");
builder.Services.AddSaPostgreSqlFileStorage("files", b => b
    .Options(ob => ob.Configure(o => o.TableName = "files")));
```

With no `IPgDataSource` and no `NpgsqlDataSource` at all, resolving the storage fails with an
`InvalidOperationException` naming both missing registrations.

## Without a Generic Host

There is no public constructor: the provider needs a partition manager, a recyclable memory-stream
manager and (optionally) a time provider, and the registration wires all three — plus the
migration and cleanup schedules. Without a `Generic Host`, build a container directly:

```csharp
var services = new ServiceCollection();

services.AddSaPostgreSqlFileStorageChained("files", b => b
        .Options(ob => ob.Configure(o => o.TableName = "files")))
    .AddDataSource(ds => ds
        .Options(ob => ob.Configure(o => o.ConnectionString = "Host=localhost;Database=mydb;...")));

await using var provider = services.BuildServiceProvider();
var storage = provider.GetRequiredKeyedService<IFileStorage>("files");
```

> A host is only needed for `ValidateOnStart()` to run at startup; without one, validation fires on
> the first read of the options (the resolve above), and the scheduled jobs never start.

## Schema resolution

`SchemaName` is optional. When left `null` the schema is resolved once at startup, in this
order:

1. the explicit `SchemaName`, if set;
2. the first entry of the resolved data source's search path
   (`...;Search Path=storage,public` → `storage`);
3. `public`.

`GetSearchPath()` parses the connection string, so no database round trip is involved.

## Validation timing

Validation runs through the standard options pipeline — at the **first read** of the options (the
storage, the DDL or the schema resolver materialises them), or at host start with
`ValidateOnStart()`:

| Problem | Failure |
|---------|---------|
| `TableName`, `SchemaName` not a bare SQL identifier (`[A-Za-z_][A-Za-z0-9_]*`, ≤ 63 chars) | `OptionsValidationException` naming the property |
| `TableName` empty/not set | `OptionsValidationException` |
| `StorageType` > 10 chars, or containing `:`, `/` or `\` (it becomes the file ID scheme) | `OptionsValidationException` |
| `Basket` outside 3–63 chars, not starting with a letter/`_`, or containing a path separator | `OptionsValidationException` |
| `ExpireDays`, `MigrationScheduleForwardDays` `< 1` | `OptionsValidationException` |
| `MaxUploadSizeBytes` `< 0` | `OptionsValidationException` |
| `FileName` longer than 512 characters, or containing a NUL byte | `ArgumentException` on upload |
| Two registrations declaring the same `TableName` | `OptionsValidationException` naming both keys |
| A second registration with the same **key** | `InvalidOperationException` at registration |
| `key` null/empty/whitespace | `ArgumentException` at registration |

`TableName` is used both for the DDL and for every query, so it is rejected rather than quietly
rewritten — `"\"files\""` used to be silently trimmed, which produced a table the provider then
failed to find.

## Settings Reference

### PostgresFileStorageOptions

| Property | Description | Default |
|----------|-------------|---------|
| `SchemaName` | PostgreSQL schema; `null` means auto-detect (see above) | `null` → search path / `public` |
| `TableName` | Table name for file data — **required**, unique per registration | — |
| `StorageType` | Scheme prefix in File ID | `"pg"` |
| `Basket` | Scope/container name (used as list partition key) | `"share"` |
| `IsReadOnly` | Prevent write/delete operations | `false` |
| `PartByRange` | Range partitioning granularity | `PartByRange.Day` |
| `MigrationScheduleForwardDays` | Days ahead to pre-create partitions | `2` |
| `ExpireDays` | Retention period before partition drop (days) | `365 * 3` |
| `MaxUploadSizeBytes` | Largest accepted upload in bytes; `0` means no limit | `0` |

### Registration extensions

| Method | Description |
|--------|-------------|
| `AddSaPostgreSqlFileStorage(string key, Action<IPostgresFileStorageBuilder>?)` | Register a keyed provider; returns the service collection |
| `AddSaPostgreSqlFileStorage(string key, PostgresFileStorageOptions)` | Same, from a prepared instance (copied, not retained) |
| `AddSaPostgreSqlFileStorage(string key, IOptions<PostgresFileStorageOptions>)` | Same, from a ready-made options instance |
| `AddSaPostgreSqlFileStorageChained(string key, Action<IPostgresFileStorageBuilder>?)` | Same, returns `IPartitionBuilder` for `.AddDataSource(...)` |

Registration keys must be unique per collection: a second call with the same key throws
`InvalidOperationException` — it would collide on the named options instance, the keyed
partitional module and the keyed `IFileStorage`.

### DI services

| Service | Purpose |
|---------|---------|
| `IFileStorage` (keyed by registration key) | The provider itself (singleton per key) |
| `IFileStorage` (unkeyed) | One alias per registration — what the hybrid container orders into the failover chain |
| `PostgresFileStorageOptions` (named by the registration key) | The storage's live options; read via `IOptionsMonitor<...>.Get(key)` |
| `IPartitionManager` (keyed) | This storage's partition maintenance, from `Sa.Partitional.PostgreSql` |
| `TimeProvider` | Defaults to `TimeProvider.System`; register your own to control `UploadedAt` |

## Dependencies

| Package | Purpose |
|---------|---------|
| `Sa.Data.PostgreSql` | Npgsql client (`IPgDataSource`) |
| `Sa.Partitional.PostgreSql` | Declarative partition management (`IPartitionManager`) |
