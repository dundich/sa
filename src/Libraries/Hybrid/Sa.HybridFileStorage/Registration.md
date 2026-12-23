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

Console.WriteLine(result.FileId);  // mem://share/42/hello.txt

// 4. Download — the stream is handed to your callback, never buffered by the hybrid layer.
bool wasFound = await storage.DownloadAsync(result.FileId, async (fileStream, token) =>
{
    using var reader = new StreamReader(fileStream, Encoding.UTF8);
    Console.WriteLine(await reader.ReadToEndAsync(token));   // Hello, HybridFileStorage!
}, ct);

// 5. Delete — a write, so read-only providers are skipped.
bool deleted = await storage.DeleteAsync(result.FileId, ct);
```

`IHybridFileStorage` is a singleton, so inject it into your own services instead of resolving it
inside handlers. Registration stays in one place: the hybrid layer is not additive, and a second
`AddSaHybridFileStorage` call throws.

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
