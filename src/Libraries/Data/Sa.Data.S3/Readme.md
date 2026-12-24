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

var client = new S3BucketClient(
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
services.AddSaS3BucketClient("my-client", o => o.Options(ob => ob.Configure(x =>
{
    x.Bucket = "mybucket";
    x.Endpoint = "http://localhost:9000";
    x.AccessKey = "ROOTUSER";
    x.SecretKey = "ChangeMe123";
})));
```

```csharp
IS3BucketClient client = serviceProvider.GetRequiredKeyedService<IS3BucketClient>("my-client");

await client.UploadFileAsync("docs/hello.txt", "text/plain", "hello"u8.ToArray(), ct);

// Presigned link, valid for an hour; null when the file does not exist.
string? url = await client.GetFileUrl("docs/hello.txt", TimeSpan.FromHours(1), ct);
```

The registration name is the key to everything: the named `HttpClient`, the settings, the options instance and the client itself. Several clients per host and the naming rules — see [Named clients](Clients.md#named-clients).

### List objects with metadata

`IS3ObjectListing` streams objects and common prefixes using ListObjectsV2. `MaxKeys`
limits each response to 1–1000 entries. The next batch is fetched on demand. LIST supplies
size, `ETag` and modification time. Use `HeadObjectAsync` for the stored content type.

```csharp
if (client is IS3ObjectListing listing)
{
    var options = new S3ListOptions("docs/", Delimiter: "/", MaxKeys: 50);
    await foreach (var item in listing.ListEntriesAsync(options, ct))
        Console.WriteLine($"{item.Key} {item.IsPrefix} {item.Metadata?.Length}");
}
```

## Guides

[Browse the guides on GitHub](https://github.com/dundich/Sa/tree/main/src/Libraries/Data/Sa.Data.S3)

- [Configure endpoints and named clients](Clients.md)

## License

MIT
