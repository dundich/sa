# Sa.Data.S3

[Русский](Readme-ru.md)

Wrapper over `HttpClient` for S3-compatible storage systems (Minio, AWS S3, DigitalOcean Spaces, etc.) with a **fully self-implemented AWS Signature Version 4** — no dependencies on AWS SDK or Minio SDK.

Start with a test bucket and credentials that allow writes and reads. Replace the sample endpoint and credentials. Read back `docs/hello.txt` to check access.

## Installation

```bash
dotnet add package Sa.Data.S3
```

## Quick Start

### Without DI

```csharp
using Sa.Data.S3;

using var client = new S3BucketClient(
    new HttpClient { Timeout = TimeSpan.FromMinutes(3) },
    new S3BucketSettings
    {
        Bucket = "mybucket",
        Endpoint = "http://localhost:9000",
        AccessKey = "ROOTUSER",
        SecretKey = "ChangeMe123"
    });

CancellationToken ct = CancellationToken.None;

await client.UploadFileAsync("docs/hello.txt", "text/plain", "hello"u8.ToArray(), ct);
// HEAD returns null for a missing key.
S3ObjectMetadata? headers = await client.HeadObjectAsync("docs/hello.txt", ct);
using Stream stream = await client.GetFileStreamAsync("docs/hello.txt", ct);
```

The options pipeline kicks in only with the DI registration; without it the transport is configured on the `HttpClient` itself (timeout, connection pool) and HTTP/2 via `S3BucketSettings.UseHttp2`. The constructor still validates the settings with the same `Validate()` the pipeline calls, so a missing bucket or a malformed endpoint fails immediately instead of mid-request.

### With DI

```csharp
services.AddSaS3BucketClient("my-client", b => b.Configure(x =>
{
    x.Bucket = "mybucket";
    x.Endpoint = "http://localhost:9000";
    x.AccessKey = "ROOTUSER";
    x.SecretKey = "ChangeMe123";
}));
```

Inject the client by key through the constructor.

```csharp
using Microsoft.Extensions.DependencyInjection;
using Sa.Data.S3;

public sealed class FileService([FromKeyedServices("my-client")] IS3BucketClient client)
{
    public Task<S3ObjectMetadata?> HeadAsync(string key, CancellationToken ct)
        => client.HeadObjectAsync(key, ct);

    public IAsyncEnumerable<string> Keys(string prefix, CancellationToken ct)
        => client.ListAsync(prefix, ct);
}
```

Use the same key when resolving the client directly.

```csharp
IS3BucketClient client = serviceProvider.GetRequiredKeyedService<IS3BucketClient>("my-client");

await client.UploadFileAsync("docs/hello.txt", "text/plain", "hello"u8.ToArray(), ct);

// Presigned link, valid for an hour; null when the file does not exist.
string? url = await client.GetFileUrlAsync("docs/hello.txt", TimeSpan.FromHours(1), ct);
```

The registration name is the key to everything: the named `HttpClient`, the settings, the options instance and the client itself. Several clients per host and the naming rules — see [Named clients](Clients.md#named-clients).

### List objects with metadata

`IS3ObjectListing` streams objects and common prefixes using ListObjectsV2. `MaxKeys`
limits each response to 1–1000 entries. The next batch is fetched on demand. LIST supplies
size, `ETag` and modification time. Use `HeadObjectAsync` for the stored content type.

```csharp
var options = new S3ListOptions("docs/", Delimiter: "/", MaxKeys: 50);
await foreach (var item in client.ListEntriesAsync(options, ct))
    Console.WriteLine($"{item.Key} {item.IsPrefix} {item.Metadata?.Length}");
```

Use `client.HeadObjectAsync(key, ct)` for one key and `client.ListAsync(prefix, ct)` for keys only. Calling `client.ListAsync()` enumerates the entire bucket. Short calls such as `client.GetFileAsync(key)` can omit the token. Pass the caller’s token whenever available.

DI exposes the same instance under the same key as `IS3ObjectMetadataProvider` and `IS3ObjectListing`. On third-party clients lacking the corresponding interface, the `HeadObjectAsync` and `ListEntriesAsync` extensions throw `NotSupportedException`.

## Guides

[Browse the guides on GitHub](https://github.com/dundich/Sa/tree/main/src/Libraries/Data/Sa.Data.S3)

- [Configure endpoints and named clients](Clients.md)

## Provider transfers

Use `services.AddSaS3BucketClientFromFactory("archive", sp => ...)` when another module owns the settings.
The factory returns `S3BucketClientSetupOptions` and runs lazily once per container on successful resolution.
Client names must be unique across both registration methods.

Resolve `IS3ObjectTransfers` with the same key for ranged reads, create-only uploads, server-side copies
and conditional deletes. Keep upload streams open until completion. A conditional delete requires a strong
quoted ETag. On a copy, a failed precondition can also mean the source changed. Check its ETag before
treating `S3DestinationExistsException` as a destination conflict.

## License

MIT
