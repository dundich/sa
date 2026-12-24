# Register providers with DI

[← Sa.HybridFileStorage](Readme.md) · [Русский](Registration-ru.md)

## Quick Start

### Registration (Generic Host)

There is no public non-DI constructor: the hybrid storage is created by
`AddSaHybridFileStorage`, and every `IFileStorage` registered before it joins the failover chain
in registration order.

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

### Administrative operations

Administrative access is off by default. Replace the facade registration above with this block,
keeping the tenant context and provider registrations. Supply application implementations of the policies and sink.

```csharp
services.AddScoped<IStorageAdminAuthorization, AdminPolicy>();
services.AddScoped<IStorageAdminAudit, AuditSink>();
services.AddScoped<IStorageAdminRevocationAuthorization, RevocationPolicy>();
services.AddSaHybridFileStorage(b => b
    .UseTenancy(TenantMode.StrictMultiTenant)
    .EnableTenantAdmin(sessionTtl: TimeSpan.FromMinutes(5)));
```

Resolve the factory from a scope. There is no direct DI registration of `IHybridFileStorageAdmin`.
The factory snapshots the request before the first check. It calls `AuthorizeAsync` for each
tenant and its own requested permissions. Authorize every requested flag for the current
caller or deny the entire session. Empty requests, duplicate tenants, empty flags and unknown
permissions are rejected. Later edits to the request cannot expand a session.

For a folder move in the `documents` basket, the following grants suffice.

```csharp
using static Sa.HybridFileStorage.StoragePermissions;
```

```csharp
var factory = scope.ServiceProvider.GetRequiredService<IHybridFileStorageAdminFactory>();
await using var admin = await factory.CreateAsync(
    new AdminAccessRequest()
        .ForTenant(42, Read | List | Delete)
        .ForTenant(100, Write),
    ct);

var sessionId = admin.SessionId;
var expiresAt = admin.ExpiresAt;
var source = admin.ForTenant(42).GetBasket("documents").Folder("reports");
var target = admin.ForTenant(100).GetBasket("documents").Folder("reports");
var options = new BatchOptions { MaxDegreeOfParallelism = 4 };
var result = await source.MoveToAsync(target, options, ct);
result.ThrowIfHasErrors();
```

Reading, metadata and path resolution require `Read`. Enumeration requires `List`.
Uploading requires `Write` and deletion requires `Delete`. Copies require source `Read`
and destination `Write`. Moves additionally require source `Delete`. Folder transfers
add source `List`. Keys supplied directly in a batch are checked individually without
requiring enumeration. For a tenant 42 key use `await admin.CopyToTenantAsync(id, 100, "documents", ct)`
or `await admin.MoveToTenantAsync(id, 100, "documents", ct)`. Grants never combine across tenants.
Unlisted tenants have no access. Choose a tenant explicitly when possible. The first requested
tenant supplies the default for `admin.GetBasket` and uploads with an omitted tenant.

### TTL and early revocation

The session lifetime starts after authorization. The default is 15 minutes. Configure a value
between 1 and 4,294,967,294 milliseconds. The clock comes from DI via `TimeProvider`.
Send the session ID to a trusted control service. Revoke from another scope as follows.

```csharp
var revoker = controlScope.ServiceProvider
    .GetRequiredService<IHybridFileStorageAdminRevoker>();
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

The required `IStorageAdminAudit.Record` sink receives policy decisions, operation outcomes,
denials and a single closing event with `EndReason` (`Disposed`, `Expired`, `Revoked` or `ScopeEnded`).
Correlate by `SessionId` and enrich with time and authenticated actor in the sink.
Implement a thread-safe non-throwing sink that also supports timer callbacks.

Single-tenant and strict modes and enabling the factory hide `Storages` and the public
built-in `IFileStorage` registrations, including keyed aliases. Register custom providers
before the facade. Limit access to infrastructure clients, credentials and DI registration
to trusted code. The regular `MultiTenant` facade still allows choosing arbitrary tenants.
Use strict mode for per-request isolation.
