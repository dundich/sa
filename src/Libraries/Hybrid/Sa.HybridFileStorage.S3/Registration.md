# Configure buckets and credentials

[← Sa.HybridFileStorage.S3](Readme.md) · [Русский](Registration-ru.md)

## Options pipeline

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

## From a configuration section

```csharp
// appsettings.json:
// { "S3FileStorage": { "Endpoint": "http://localhost:9000", "AccessKey": "…", "SecretKey": "…", "Bucket": "mybucket", "Basket": "uploads" } }
builder.Services.AddSaS3FileStorage(b => b.FromConfiguration("S3FileStorage"));
```

The section binds in a fixed slot **first**, so an `Options(...)` `Configure` has the last word.
The `Options(...)` actions replay after the registration's own `PostConfigure` and `Validate`, so
your checks add to the built-in ones instead of replacing them.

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

## Dependencies

| Package | Purpose |
|---------|---------|
| `Sa.Data.S3` | S3 client (`IS3BucketClient`, `S3BucketClient`) |
| `Sa` | Shared utilities (`MimeTypeMap`) |

The `AddSaS3FileStorage` extension method registers one `IS3BucketClient` per call — keyed by the
registration's name and built from its very options — through the same internal HTTP wiring
(pool, resilience, handler lifetime) that the public named `AddSaS3BucketClient(name, ...)` uses.
