# Sa.HybridFileStorage.S3

[Русский](Readme-ru.md)

S3-compatible cloud storage provider for `Sa.HybridFileStorage`. Wraps Minio/AWS S3 with automatic bucket creation, MIME type detection, and streaming file I/O.

Use a test bucket. Replace the credentials below and check that the application can read back a small object.

## Installation

```powershell
dotnet add package Sa.HybridFileStorage.S3
```

This package depends on `Sa.Data.S3` which provides the underlying `IS3BucketClient`.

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

## Guides

[Browse the guides on GitHub](https://github.com/dundich/Sa/tree/main/src/Libraries/Hybrid/Sa.HybridFileStorage.S3)

- [Configure buckets and credentials](Registration.md)
- [Upload and retrieve objects](Operations.md)

## License

MIT
