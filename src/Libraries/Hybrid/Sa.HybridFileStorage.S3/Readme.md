# Sa.HybridFileStorage.S3

**English** | [Русский](Readme-ru.md)

S3-compatible cloud storage provider for `Sa.HybridFileStorage`. Wraps Minio/AWS S3 with automatic bucket creation, MIME type detection, and streaming file I/O.

---

## Table of Contents

- [Overview](#overview)
- [File ID Format](#file-id-format)
- [Installation](#installation)
- [Quick Start](#quick-start)
  - [Registration](#registration)
  - [Options pipeline](#options-pipeline)
- [CRUD Examples](#crud-examples)
- [Settings Reference](#settings-reference)
- [Dependencies](#dependencies)

---

## Overview

`S3FileStorage` implements `IFileStorage` backed by any S3-compatible service (AWS S3, MinIO, DigitalOcean Spaces, etc.). Key characteristics:

- **Auto bucket creation** — creates the target bucket on first upload if it doesn't exist (thread-safe, single-flight)
- **MIME type detection** — resolves content type from file extension using `MimeTypeMap`
- **Streaming uploads/downloads** — uses `IS3BucketClient` for memory-efficient transfers
- **Thread-safe initialization** — concurrent `EnsureBucket` calls are deduplicated via `Interlocked.CompareExchange`

---

## File ID Format

```
s3://{basket}/{tenantId}/{fileName}
```

**Examples:**
- `s3://uploads/42/document.pdf`
- `s3://avatars/7/profile.png`
- `s3://backups/100/database.sql`

---

## Installation

```powershell
dotnet add package Sa.HybridFileStorage.S3
```

This package depends on `Sa.Data.S3` which provides the underlying `IS3BucketClient`.

---

## Quick Start

### Registration

The storage is created by `AddSaS3FileStorage` — there is no public constructor. Each call
registers one storage with its own named options instance and its own keyed bucket client:

```csharp
using Microsoft.Extensions.Hosting;
using Sa.HybridFileStorage.Domain;
using Sa.HybridFileStorage.S3;

var builder = Host.CreateApplicationBuilder(args);

builder.Services.AddSaS3FileStorage(o => o.Options(ob => ob.Configure(x =>
{
    x.Endpoint = "http://localhost:9000";
    x.AccessKey = "ROOTUSER";
    x.SecretKey = "ChangeMe123";
    x.Bucket = "mybucket";
    x.Basket = "uploads";
    x.Region = "us-east-1";
})));

var host = builder.Build();

// Every call adds one IFileStorage; this resolves the storage registered above. When several S3
// storages live in one container, use GetServices<IFileStorage>() or let the hybrid container
// order them into the failover chain.
var storage = host.Services.GetRequiredService<IFileStorage>();
```

### Options pipeline

`AddSaS3FileStorage` takes the standard options callback, so configuration goes through
`Configure` / `PostConfigure` / `Validate` like any other options type:

```csharp
using Sa.HybridFileStorage.S3;

builder.Services.AddSaS3FileStorage(o => o.Options(ob => ob.Configure(x =>
{
    x.Endpoint = "http://localhost:9000";
    x.AccessKey = "ROOTUSER";
    x.SecretKey = "ChangeMe123";
    x.Bucket = "mybucket";
    x.Basket = "uploads";
    x.Region = "us-east-1";
})));
```

The bucket client is created per registration — keyed by the registration's name and built from
its very options — and resolved together with its storage. A shared bare `IS3BucketClient` is not
provided by the hybrid registration; register a named client with `AddSaS3BucketClient(name, ...)`
and resolve it via `GetRequiredKeyedService<IS3BucketClient>(name)` if you need one.

Transport tuning is not a nested object here — `TotalRequestTimeout`, `ConnectionPoolLifetime`
and `HandlerLifetime` are properties of the same options instance the bucket client is built
from.

### From a configuration section

```csharp
// appsettings.json:
// { "S3FileStorage": { "Endpoint": "http://localhost:9000", "AccessKey": "…", "SecretKey": "…", "Bucket": "mybucket", "Basket": "uploads" } }
builder.Services.AddSaS3FileStorage(b => b.FromConfiguration("S3FileStorage"));
```

The section binds in a fixed slot **first**, so an `Options(...)` `Configure` has the last word.
The `Options(...)` actions replay after the registration's own `PostConfigure` and `Validate`, so
your checks add to the built-in ones instead of replacing them.

---

## CRUD Examples

### Upload from Stream

```csharp
using var stream = new MemoryStream(Encoding.UTF8.GetBytes("Hello, S3!"));
var result = await storage.UploadAsync(
    new UploadFileInput { FileName = "hello.txt", TenantId = 1 },
    stream, ct);

// File stored at: mybucket/uploads/1/hello.txt
// Content-Type: text/plain (auto-detected from extension)
```

### Upload Large Files

```csharp
// Streaming large files without loading into memory
await using var fs = new FileStream(@"C:\large\data.zip", new FileStreamOptions
{
    Mode = FileMode.Open,
    Access = FileAccess.Read,
    Share = FileShare.Read,
    Options = FileOptions.Asynchronous | FileOptions.SequentialScan
});

var result = await storage.UploadAsync(
    new UploadFileInput { FileName = "data.zip", TenantId = 5 },
    fs, ct);
```

### Download to Memory

```csharp
byte[]? downloaded = default;
await storage.DownloadAsync(result.FileId, async (stream, token) =>
{
    downloaded = await stream.ReadAllBytesAsync(token);
}, ct);
```

### Download to Disk

```csharp
await using var destination = new FileStream(@"C:\output\downloaded.pdf", FileMode.Create);
await storage.DownloadAsync(result.FileId, async (source, token) =>
    await source.CopyToAsync(destination, 1024 * 1024, token),  // 1 MB buffer
    ct);
```

### Get Metadata

```csharp
var metadata = await storage.GetMetadataAsync(result.FileId, ct);
if (metadata != null)
{
    Console.WriteLine($"Basket: {metadata.Basket}");       // uploads
    Console.WriteLine($"Tenant: {metadata.TenantId}");      // 42
    Console.WriteLine($"Name: {metadata.FileName}");        // document.pdf
    Console.WriteLine($"Type: {metadata.StorageType}");     // s3
}
```

### Delete

```csharp
bool deleted = await storage.DeleteAsync(result.FileId, ct);
// Returns true for any fileId this storage accepts — S3 deletes silently ignore missing objects.
// Set CheckFileExistsOnDelete = true to send a HEAD first and return false for a missing object.
```

---

## Settings Reference

### S3FileStorageOptions

| Property | Description | Default |
|----------|-------------|---------|
| `Endpoint` | S3-compatible endpoint URL | *(required)* |
| `AccessKey` | Access key ID | *(required)* |
| `SecretKey` | Secret access key | *(required)* |
| `Bucket` | Target bucket name | *(required)* |
| `Basket` | Scope/container prefix within the bucket | `"share"` |
| `Region` | AWS region for SigV4 signing | `"eu-central-1"` |
| `StorageType` | Scheme prefix in File ID | `"s3"` |
| `IsReadOnly` | Prevent write/delete operations | `false` |
| `CheckFileExistsOnDelete` | HEAD the object before DELETE so a missing file returns `false`; requires `s3:GetObject` and adds a round trip | `false` |
| `TotalRequestTimeout` | Per-request timeout | `180 sec` |
| `ConnectionPoolLifetime` | Connection pool lifetime | `15 min` |
| `HandlerLifetime` | HttpClient handler lifetime | `∞` (infinite) |
| `Service`, `UseHttp2` | SigV4 service name / force HTTP/2 | `"s3"` / `false` |

`S3FileStorageOptions` is a single mutable type served by the options pipeline, and it inherits
the connection and transport settings from `S3BucketClientSetupOptions` — the very type the bucket
client is constructed from. There is no second copy and no hand-written projection, which is how
`UseHttp2` used to be configurable yet never applied.

### Options are validated

Values are normalised first (`PostConfigure`), then validated. `ValidateOnStart()` turns an
invalid configuration into an `OptionsValidationException` at host start rather than a bare
`UriFormatException` from the middle of the first upload:

| Property | Requirement |
|----------|-------------|
| `Endpoint` | absolute `http(s)` URL, not blank |
| `AccessKey`, `SecretKey`, `Bucket` | not null or blank |
| `StorageType` | at most 10 characters, no `:`, `/` or `\` (it becomes the file ID scheme) |
| `Basket` | 3-63 characters, starts with a letter or `_`, no path separator |
| `TotalRequestTimeout`, `ConnectionPoolLifetime` | positive |
| `HandlerLifetime` | positive, or `Timeout.InfiniteTimeSpan` |

The same checks stay usable from a non-DI path:

```csharp
options.Validate(); // throws DataAnnotations.ValidationException naming the offending option
```

### Several S3 storages per service collection

Registration is additive: every `AddSaS3FileStorage` call registers one `IFileStorage` with its
own named options instance and its own keyed bucket client. Several S3 storages — even several
in the same basket, which is how two buckets back one folder — coexist in one collection:

```csharp
// Two buckets, one folder: reads probe bucket-a first and continue to bucket-b on a miss
// (same storage type), uploads are first-wins into bucket-a.
builder.Services.AddSaS3FileStorage(o => o.Options(ob => ob.Configure(x =>
{
    x.Endpoint = "http://localhost:9000";
    x.AccessKey = "ROOTUSER";
    x.SecretKey = "ChangeMe123";
    x.Bucket = "bucket-a";
})));
builder.Services.AddSaS3FileStorage(o => o.Options(ob => ob.Configure(x =>
{
    x.Endpoint = "http://localhost:9000";
    x.AccessKey = "ROOTUSER";
    x.SecretKey = "ChangeMe123";
    x.Bucket = "bucket-b";
})));
```

Each registration's options live under a unique name, and the bucket client is built from that
very instance and keyed by the same name — so no two storages ever share a client or an options
instance, and the settings of one registration can never merge into another. The registration
order is the probing order of the basket's chain.

Rotate credentials or retarget a bucket by editing that storage's registration, not by adding
another that would compete for the same play.

---


## Dependencies

| Package | Purpose |
|---------|---------|
| `Sa.Data.S3` | S3 client (`IS3BucketClient`, `S3BucketClient`) |
| `Sa` | Shared utilities (`MimeTypeMap`) |

The `AddSaS3FileStorage` extension method registers one `IS3BucketClient` per call — keyed by the
registration's name and built from its very options — through the same internal HTTP wiring
(pool, resilience, handler lifetime) that the public named `AddSaS3BucketClient(name, ...)` uses.

---

## License

MIT
