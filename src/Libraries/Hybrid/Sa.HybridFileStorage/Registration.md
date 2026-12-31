# Register providers with DI

[← Sa.HybridFileStorage](Readme.md) · [Русский](Registration-ru.md)

## Quick Start

### Registration (Generic Host)

Call `AddSaHybridFileStorage` once. The `AddSa…FileStorage` methods work before that call,
inside its builder and afterwards. Call order determines the default failover order.

```csharp
using Microsoft.Extensions.Hosting;
using Sa.HybridFileStorage;
using Sa.HybridFileStorage.Domain;
using Sa.HybridFileStorage.FileSystem;
using Sa.HybridFileStorage.S3;
using System.Text;

var builder = Host.CreateApplicationBuilder(args);

// 1. Providers register themselves. Each call adds an IFileStorage — and, for the filesystem,
//    its own keyed temp folder. Several providers (and several baskets) can coexist.
builder.Services
    .AddSaInMemoryFileStorage()
    .AddSaFileSystemFileStorage("files", b => b
        .Options(ob => ob.Configure(x => x.Basket = "documents"))
        .TempFolder(tb => tb.Options(ob => ob.Configure(folder =>
            folder.RootPath = @"C:\data\files"))))
    .AddSaS3FileStorage(o => o.Options(ob => ob.Configure(x =>
    {
        x.Endpoint = "http://localhost:9000";
        x.AccessKey = "ROOTUSER";
        x.SecretKey = "ChangeMe123";
        x.Bucket = "mybucket";
        x.Basket = "uploads";
    })));

// 2. Build the hybrid container (one call; a second one throws). Logging interceptors are optional.
builder.Services.AddSaHybridFileStorage(cfg => cfg.AddLogging());

var host = builder.Build();
var storage = host.Services.GetRequiredService<IHybridFileStorage>();

// 3. Upload — routed to the first writable provider of the basket ("share" → in-memory).
using var stream = new MemoryStream("Hello, HybridFileStorage!"u8.ToArray());
var result = await storage.UploadAsync(
    basket: "share",
    input: new UploadFileInput { FileName = "hello.txt", TenantId = 42 },
    fileStream: stream,
    cancellationToken: ct);

Console.WriteLine(result.Id);  // mem://share/42/hello.txt

// 4. Download — the stream is handed to your callback, never buffered by the hybrid layer.
bool wasFound = await storage.TryDownloadAsync(result.Id, async (fileStream, token) =>
{
    using var reader = new StreamReader(fileStream, Encoding.UTF8);
    Console.WriteLine(await reader.ReadToEndAsync(token));   // Hello, HybridFileStorage!
}, ct);

// 5. Delete — a write, so read-only providers are skipped.
bool deleted = await storage.TryDeleteAsync(result.Id, ct);
```

The default mode is `MultiTenant`. For per-request isolation configure [tenants](Registration.md#tenants) with `StrictMultiTenant` and `ITenantContext`.

#### Minimal DI registration

For quick setups, each provider has its own extension method:

```csharp
// In-Memory only
builder.Services.AddSaInMemoryFileStorage();

// File System only
builder.Services.AddSaFileSystemFileStorage("files", b => b
    .Options(ob => ob.Configure(x => x.Basket = "documents"))
    .TempFolder(tb => tb.Options(ob => ob.Configure(folder =>
        folder.RootPath = @"C:\data\files"))));

// S3 only
builder.Services.AddSaS3FileStorage(o => o.Options(ob => ob.Configure(x =>
{
    x.Endpoint = "http://localhost:9000";
    x.AccessKey = "ROOTUSER";
    x.SecretKey = "ChangeMe123";
    x.Bucket = "mybucket";
    x.Basket = "uploads";
})));

// Then register the hybrid layer
builder.Services.AddSaHybridFileStorage(cfg => cfg.AddLogging());
```

## Custom providers

Version 0.23 changes the `IFileStorage` contract. Implement `DownloadAsync(FilePath, …)`,
`DeleteAsync(FilePath, …)` and `GetPathMetadataAsync(FilePath, …)`. String methods handle
exact keys. Read `UploadFileInput.Address` for reference uploads and fall back to `FileName`
for raw inputs or generated unique names. Keep the basket and storage type stable after
registration because Hybrid caches provider routes.

Implement `IFileBrowser.ResolveAsync(FilePath, bool, CancellationToken)` for direct lookup.
Return null on a miss, throw on ambiguity and include expiration metadata on reads.
Use `new StorageCandidate(FileId.FromPath(this, address))` for keys without a timestamp.
The default implementation calls older string lookup methods and can allocate substrings.

Implement `IFileStorage` from `Sa.HybridFileStorage.Domain`. The storage classes, client and
options below are application types. Choose one registration path per instance.

```csharp
using Microsoft.Extensions.DependencyInjection;
using Sa.HybridFileStorage;
using Sa.HybridFileStorage.Domain;

services.AddSaFileStorage<ArchiveStorage>();
services.AddSaHybridFileStorage(h => h
    .AddStorage<BlobStorage, BlobOptions>(o => o.Basket = "docs")
    .AddStorage("backup", sp => new BackupStorage(sp.GetRequiredService<BackupClient>()))
    .AddSaInMemoryFileStorage());
```

- `AddStorage<TStorage>()` resolves constructor dependencies from DI. Providers are singletons even with a scoped facade. Use thread-safe dependencies independent of the current request.
- `AddStorage<TStorage, TOptions>(configure)` requires an options class with a public parameterless constructor. Each registration has its own named options. The storage constructor receives the actual `TOptions` value and its other dependencies from DI.
- The factory in `AddStorage(sp => new MyStorage(...))` creates a DI-owned singleton. Avoid returning an object already owned by DI. The optional key must be unique across providers including FileSystem and Postgres. In unrestricted mode `GetRequiredKeyedService<IFileStorage>("backup")` returns the same instance that appears once in the chain. For keyed providers implementing `IDisposable` or `IAsyncDisposable`, the unkeyed registration exposes an `IFileStorage` wrapper. Optional interfaces remain available by key and inside Hybrid.
- Each overload also works as `services.AddSaFileStorage(...)`. Package authors can wrap provider and dependency registration with `h.ConfigureServices(s => s.AddMyStorage(...))`. Use `s.IsSaFileStorageRegistered(key)` to check a key before registering dependencies.
- Direct `AddSingleton<IFileStorage, MyStorage>()` works before the facade. After protection is enabled, a direct registration stays public and misses the protected chain. Use `AddSaFileStorage` to support either order.
- `ConfigureStorage((sp, c) => c.AddStorage(instance))` appends an existing object after all DI providers. Its owner handles disposal. When using `OrderTypes` or `OrderBasketTypes`, include the new provider’s `StorageType` in the list.

## Provider contracts

Basic CRUD requires only `Sa.HybridFileStorage.Domain.IFileStorage`. Hybrid discovers optional
interfaces from `Sa.HybridFileStorage.Providers` on the same instance. No separate DI registration
is needed. Set `Capabilities` to reflect the actual backend configuration and read-only policy.

| Interface | Purpose | InMemory | FileSystem | S3 | Postgres |
|---|---|:---:|:---:|:---:|:---:|
| `IRangeSource` | Byte ranges | ✓ | ✓ | ✓ | ✓ |
| `INativeTransfer` | Backend copy or move | ✓ | ✓ | ✓ | ✓ |
| `IAccessTransfer` | Transfers in an access session | — | ✓ | ✓ | ✓ |
| `IConditionalSourceDelete` | Separate conditional source deletion after copy | — | — | ✓ | — |
| `IStorageCounter` | Exact count without enumeration | ✓ | — | — | ✓ |
| `IFileBrowser.ResolveAsync` | Exact path lookup | ✓ | ✓ | ✓ | ✓ |
| `IVersionedStorage` | Conditional delete and advanced upload options | — | — | — | ✓ |
| `ITenantPartitions` | Tenant partitions and statistics | — | — | — | ✓ |

### Reading and browsing

Implement `IRangeSource` and set `StorageCapabilities.RangeRead` for direct reads.
Here `OpenReadAsync` opens a seekable stream. Pass the full object size to the callback
when known. An offset beyond EOF yields an empty stream.

```csharp
using Sa.HybridFileStorage;
using Sa.HybridFileStorage.Providers;

// Inside a provider implementing IRangeSource
public async Task ReadRangeAsync(FileId id, long offset, long length,
    Func<Stream, long?, CancellationToken, Task> consume, CancellationToken ct)
{
    await using var source = await OpenReadAsync(id, ct);
    source.Position = Math.Min(offset, source.Length);
    using var window = ProviderStreams.LimitRead(source, length, ct);
    await consume(window, source.Length, ct);
}
```

`LimitRead` leaves its source open. For staging use
`await using var staged = ProviderStreams.OpenTemporary();` to delete the file on close.
On upload, `input.ResolveContentType()` prefers the explicit media type, then the extension
and finally `application/octet-stream`.

When implementing `IFileBrowser`, apply `scan.MatchesPath` before loading metadata.
Collapse child folders only when `scan.GroupFolders` is true. Keys suffice for
`scan.OmitDetails`. Check `scan.Query.NeedsMetadata` for filters. Mark partial metadata
with `new StorageCandidate(id, info) { CanEnrich = true }`. Hybrid applies pagination
after visibility checks. Return `null` from `CountAsync` to fall back to enumeration
when the provider cannot compute an exact count.

### Copy and move

- Return `null` from `INativeTransfer.TryTransferAsync` only before any side effects.
  Throw on failure once writing starts. Set `AtomicMove` only for an atomic move that
  verifies the source. `CopyOnly` delegates source deletion to Hybrid.
- Use `throw StorageConflict.AlreadyExists();` only for a confirmed destination collision.
  Only this signal enables `Skip` and `Rename`. A changed source or transport failure must propagate.
- In `IAccessTransfer`, verify the expected source version and destination write conditions.
  Call `guard.Check()` immediately before committing and abort if it throws. Do not retain
  callbacks after returning. `guard.Progress` accepts cumulative bytes. Only copies can
  return `null` before mutation for a streaming fallback.
- For `guard.Move`, perform an atomic move or implement `IConditionalSourceDelete`.
  In the latter case only copy the data. Hybrid authorizes deletion separately and
  calls `DeleteOriginalAsync`. Delete only the unchanged source version.

## Key Features

- ✅ **Unified API** — Single `IHybridFileStorage` interface for all storage providers
- ✅ **Basket-Tenant isolation** — Multi-tenant support with scoped storage containers
- ✅ **Failover** — Automatic provider switching when one backend fails
- ✅ **Streaming support** — Memory-efficient file transfers via `Stream`
- ✅ **Native AOT ready** — Full compatibility with .NET 10 Native AOT
- ✅ **Batch operations** — Bulk file processing with configurable parallelism
- ✅ **Interceptors** — Upload/download/delete lifecycle hooks for cross-cutting concerns
- ✅ **Read-only mode** — Protect storage from accidental modifications

## Tenants

Choose one mode in a single call to `AddSaHybridFileStorage`.

| Configuration | Tenant selection | Facade lifetime |
|---|---|---|
| `b.UseTenancy(TenantMode.SingleTenant, tenantId: 42)` | One fixed ID, defaulting to 0 | Singleton |
| `b.UseTenancy(TenantMode.MultiTenant)` | Explicit selection through `storage.ForTenant(42).GetBasket("docs")`, `basket.ForTenant(42)`, `UploadFileInput.TenantId` or `FileId`. Defaults to 0 | Singleton |
| `b.UseTenancy(TenantMode.StrictMultiTenant)` | Current `ITenantContext.TenantId` from DI | Scoped |

The default is `MultiTenant` for compatibility. The application authorizes tenant selection in this mode.
In `SingleTenant` and `StrictMultiTenant`, uploads inherit the facade tenant if omitted.
Explicit zero is checked like any other value. Foreign IDs raise `UnauthorizedAccessException`,
including in `Try` methods, basket selection and copy destination overrides. Batches report denied items in `Failed`.

### Request context

```csharp
services.AddSaInMemoryFileStorage(new InMemoryFileStorageOptions { Basket = "docs" });
services.AddScoped<ITenantContext, RequestTenant>();
services.AddSaHybridFileStorage(b => b.UseTenancy(TenantMode.StrictMultiTenant));
```

Supply an application implementation of `ITenantContext` such as `RequestTenant`. Return a non-negative
ID from authenticated identity and throw when unavailable. Zero is a valid tenant. The first
resolution captures the tenant for the scope. Changing the ID within that scope blocks subsequent
access. Strict resolution requires a registered context. Use one scope per tenant for background jobs.

All four application interfaces share the same scoped facade in strict mode. Keep the facade,
baskets and references within that scope. Providers and interceptors remain shared.
Existing `FileId` calls such as `await storage.GetInfoAsync(id, ct)` continue to work.

### Access sessions

Scoped access is off by default. Replace the facade registration above with this block,
keeping the tenant context and provider registrations. Supply application implementations of the policies and sink.

```csharp
services.AddScoped<IStorageAuthorization, AccessPolicy>();
services.AddScoped<IStorageAudit, AuditSink>();
services.AddScoped<IStorageAccessRevocationAuthorization, RevocationPolicy>();
services.AddSaHybridFileStorage(b => b
    .UseTenancy(TenantMode.StrictMultiTenant)
    .EnableAccess(sessionTtl: TimeSpan.FromMinutes(5)));
```

Resolve the factory from a scope. There is no direct DI registration of `IStorageAccess`.
The factory snapshots the rules and limits before the first check. Implement
`IStorageAuthorization.AuthorizeAsync(rule, limits, ct)` to verify the caller, tenant,
basket, folder, extensions, every flag and effective limits for each rule. A single denial
rejects the entire request. Duplicate scopes are invalid. Later edits cannot expand a session.

For a folder move in the `documents` basket, the following grants suffice.

```csharp
using static Sa.HybridFileStorage.StoragePermissions;
```

```csharp
var factory = scope.ServiceProvider.GetRequiredService<IStorageAccessFactory>();
await using var access = await factory.CreateAsync(
    new StorageAccessRequest()
        .ForTenant(42, Read | List | Delete)
        .ForTenant(100, Write),
    ct);

var sessionId = access.SessionId;
var expiresAt = access.ExpiresAt;
var source = access.ForTenant(42).GetBasket("documents").Folder("reports");
var target = access.ForTenant(100).GetBasket("documents").Folder("reports");
var options = new BatchOptions { MaxDegreeOfParallelism = 4 };
var result = await source.MoveToAsync(target, options, ct);
result.ThrowIfHasErrors();
```

Reading, metadata and path resolution require `Read`. Enumeration requires `List`.
Uploading requires `Write` and deletion requires `Delete`. Copies require source `Read`
and destination `Write`. Moves additionally require source `Delete`. Folder transfers
add source `List`. Keys supplied directly in a batch are checked individually without
requiring enumeration. For a tenant 42 key use `await access.CopyToTenantAsync(id, 100, "documents", ct)`
or `await access.MoveToTenantAsync(id, 100, "documents", ct)`. Grants never combine across tenants.
Unlisted tenants have no access. Choose a tenant explicitly when possible. The first requested
tenant supplies the default for `access.GetBasket` and uploads with an omitted tenant.

### S3 and filesystem transfers through Access

The example enables both [S3 preconditions](../Sa.HybridFileStorage.S3/Registration.md).
For the [filesystem provider](../Sa.HybridFileStorage.FileSystem/Operations.md) use `fs://` for both IDs.
A copy alone requires only `Read` on the source.

```csharp
using static Sa.HybridFileStorage.StoragePermissions;

await using var access = await factory.CreateAsync(
    new StorageAccessRequest()
        .ForTenant(42, Read | Delete, "documents", "reports", [".pdf"])
        .ForTenant(100, CreateOnly, "documents", "reports", [".pdf"])
        .WithLimits(maxTotalReadBytes: 64L << 20, maxOperations: 2), ct);

var a = FileId.Parse("s3://documents/42/reports/a.pdf");
var b = FileId.Parse("s3://documents/42/reports/b.pdf");
var copy = await access.CopyToTenantAsync(a, 100, "documents", ct);
var move = await access.MoveToTenantAsync(b, 100, "documents", ct);
FileId destination = move.Destination.Id;
```

Each file counts once. The session reserves its size and charges both byte counters on publication,
even if a subsequent S3 delete fails. Both grants and limits apply to IDs, references and batches.
Native routes require unambiguous providers and no stream interceptors. Native moves reject
ambiguous destinations or interceptors. Mixed providers and different S3 endpoints still stream.
Use `TransferOptions.RequireUnchangedSource` to require an atomic move.

### PostgreSQL copies and moves through Access

Copies require only `Read` on the source. In one database under the same role, PostgreSQL
runs `INSERT … SELECT`. The application receives metadata while the payload stays in the database.
The copy retains the path, JSON and Content-Type. The destination supplies the default lifetime.

The ordinary StrictMultiTenant facade stays bound to ITenantContext. The factory asks the
application policy to approve each grant separately. A known file ID needs two grants.

```csharp
using static Sa.HybridFileStorage.StoragePermissions;

var id = FileId.Parse("pg://documents/42/reports/report.pdf");
await using var access = await factory.CreateAsync(
    new StorageAccessRequest()
        .ForTenant(42, Read, "documents", "reports", [".pdf"], 10_485_760)
        .ForTenant(100, CreateOnly, "archive", "reports", [".pdf"], 10_485_760)
        .WithLimits(maxTotalReadBytes: 10_485_760, maxOperations: 1), ct);

var copied = await access.CopyToTenantAsync(id, 100, "archive", ct);
FileId destination = copied.Id;
```

For a move, grant `Read | Delete` instead of `Read` and call
`var moved = await access.MoveToTenantAsync(id, 100, "archive", ct);` The new key is available as `moved.Destination.Id`.

The path is preserved. Write permits replacement and CreateOnly rejects collisions.
For moves within one PostgreSQL database and role, the source delete and
destination insert share a transaction. SQL checks source version and size. Cancellation,
session lifetime and tenant suspension are checked before commit. Provisioning can leave an
empty partition. Cancellation after commit cannot undo the move. If the connection fails
during commit, verify both keys before retrying.

Size limits apply on both sides. The session reserves the entire size and adds it to
BytesRead and BytesWritten on success even though the payload stays in PostgreSQL.
Rollback releases the reservation. An admitted copy or move counts once. Folder and batch
operations commit each file individually.

Copies use the checked streaming path for different databases or roles, ambiguous routes,
stream interceptors or custom writes (explicit attributes, changed Content-Type or `CreateUnique`).
SQL errors never retry through a stream. Single-file SQL copy progress jumps from 0 to 100 on commit.

Shared pools need no database identity probe. Separate pools need available connections on
both sides to verify a transaction advisory lock in the same database and matching roles.
For moves, different databases or roles, ambiguous targets and stream interceptors on these routes
fail without falling back to copy then delete. For other storage types use TransferOptions
with RequireUnchangedSource set to true when atomicity is required.

### Folder rules and usage

Use `using static Sa.HybridFileStorage.StoragePermissions;`. This agent can read reports and create
new output files. Choose a fresh name in `generated` when repeating the example.

```csharp
var factory = scope.ServiceProvider.GetRequiredService<IStorageAccessFactory>();
await using var access = await factory.CreateAsync(
    new StorageAccessRequest()
        .ForTenant(42, ReadOnly, "documents", "reports",
            extensions: [".pdf", ".docx", ".txt"], maxFileBytes: 10 * 1024 * 1024)
        .ForTenant(42, CreateOnly, "documents", "generated",
            extensions: [".json", ".md"], maxFileBytes: 2 * 1024 * 1024)
        .WithLimits(maxTotalReadBytes: 50 * 1024 * 1024, maxOperations: 100)
        .WithTtl(TimeSpan.FromMinutes(3)), ct);

var docs = access.ForTenant(42).GetBasket("documents");
await foreach (var file in docs.Folder("reports").EnumerateEntriesAsync(ct))
    Console.WriteLine(file.Name);
var id = await docs.File("reports/summary.txt").ResolveAsync(ct);
var text = await access.ReadAllTextAsync(id, 10 * 1024 * 1024, ct);
using var content = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(text));
await docs.File("generated/summary.md").UploadAsync(content, ct);

var usage = access.Usage;
Console.WriteLine($"{usage.BytesRead} / {usage.BytesWritten} / {usage.OperationCount} / {usage.RemainingTtl}");
```

Omit the basket for all tenant baskets, or the folder for the entire basket. Folders include
descendants. The most specific rule replaces the broader one. Paths are case-sensitive.
The final extension is case-insensitive. `ReadOnly` grants `Read | List`. Listing requires
access to the requested folder and filters entries by `List` and extension. With a size limit, lists
hide oversized files and unknown lengths. The same rules apply to `FileId`.
Timestamped providers must declare `IdFormat = FileIdFormat.WithTimestamp`.

Wherever `Write` is required, `CreateOnly` permits atomic creation. This requires a
single provider in the basket chain supporting `StorageCapabilities.CreateNew`.
Memory, PostgreSQL and the built-in filesystem support this mode. S3 requires
`SupportsConditionalWrites`. Unsupported or ambiguous routes fail closed. Copies and moves check both rules,
including destination size and extension.

Each `access.Usage` returns a fresh session-wide snapshot.

- `OperationCount` counts admitted attempts including misses and failures. A single-file
  copy or move counts once. Folder transfers count one listing plus one operation per
  admitted file. Internal steps do not consume additional slots.
- `BytesRead` counts bytes consumed from the stream plus the size of committed native transfers. The full
  file must fit the remaining budget. Unused reservations are released after the callback.
  Concurrent calls can be denied while a reservation is active.
- `BytesWritten` counts bytes consumed by the provider for successful uploads, including native transfers.
- `RemainingTtl` is null without a timer and zero for a closed timed session.
  Usage remains available after closure.

Limits raise `UnauthorizedAccessException`. Size-limited uploads and limited downloads
of unknown length use a temporary file deleted on close to check content before delivery.
Provide a private temporary directory with sufficient space. Read streams are forward-only,
read-only and valid only inside the callback. Session results omit local paths and download URLs.

### TTL and early revocation

`EnableAccess()` without `WithTtl` has no expiration. Optional `sessionTtl` sets the default and maximum. The shorter duration applies after authorization. Configure a value
between 1 and 4,294,967,294 milliseconds. The clock comes from DI via `TimeProvider`.
Send the session ID to a trusted control service. Revoke from another scope as follows.

```csharp
var revoker = controlScope.ServiceProvider
    .GetRequiredService<IStorageAccessRevoker>();
bool revoked = await revoker.RevokeAsync(sessionId, ct);
```

The separate `CanRevokeAsync` policy must authorize the caller before any lookup.
Denial raises `UnauthorizedAccessException`. A missing or already closed session returns false.
File permissions do not authorize revocation.

Expiration, explicit revocation, disposal and scope exit close the session. Subsequent
operations using its references, baskets and file IDs throw `ObjectDisposedException`.
The key remains usable by another authorized session. Running operations receive cancellation.
Providers and callbacks must honor the token. Committed writes remain in place and blocking
I/O that ignores cancellation may continue.

The registry is local to one root DI container. In multi-process deployments route the
command to the owning process or broadcast it to every instance over a trusted channel.
There is no automatic cross-process propagation.

### Audit and trust boundary

The required `IStorageAudit.Record` sink receives policy decisions, operation outcomes,
denials and a single closing event with `EndReason` (`Disposed`, `Expired`, `Revoked` or `ScopeEnded`).
Correlate by `SessionId` and enrich with time and authenticated actor in the sink.
Implement a thread-safe non-throwing sink that also supports timer callbacks.

Single-tenant and strict modes and enabling the factory hide `Storages` and the public
`IFileStorage` registrations, including keyed aliases. Use `AddSaFileStorage` for custom providers.
Limit access to infrastructure clients, credentials and DI registration
to trusted code. The regular `MultiTenant` facade still allows choosing arbitrary tenants.
Use strict mode for per-request isolation.

## Tenant management

`EnableTenantManagement()` enables `ITenantStorageManager` with a separate
`ITenantStorageAuthorization` policy and `IStorageAudit` sink. All providers support physical
file statistics and local suspension per tenant and basket.
[Session revocation and partition management](../Sa.HybridFileStorage.Postgres/Partitions.md).

### A shared PostgreSQL login

Authenticate the caller and verify tenant membership in the application. Provide a scoped
`ITenantContext` that fails closed and configure `UseTenancy(TenantMode.StrictMultiTenant)`.
A client-supplied tenant ID alone is insufficient. Default MultiTenant trusts the caller.
Strict mode rejects foreign FileIds. For per-user rules within a tenant expose only authorized
Access operations. The ordinary facade does not apply session rules. The provider filters by
tenant_id and does not configure RLS or forward end-user identity. Direct SQL bypasses Hybrid.
