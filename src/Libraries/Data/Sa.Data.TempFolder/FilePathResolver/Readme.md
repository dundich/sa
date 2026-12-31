# FilePathResolver — Sa.Data.TempFolder

[Русский](Readme-ru.md)

Companion component of the package: the namespace `Sa.Data.TempFolder.FilePathResolver` lives in
its own folder, made of two files.

| File | Contents |
|---|---|
| `FilePathResolver.cs` | `IFilePathResolver` (the contract), `IFileSystemService` (the file-system seam), `DefaultFileSystemService` (the internal disk-backed seam) and the `FilePathResolver` class — the resolver itself. |
| `Setup.cs` | `Setup.AddFilePathResolver(...)` — the keyed DI registration. |

Finish configuring the resolver before concurrent calls to `ResolvePath`. Calling `WithMap` or `WithPossibleExtensions` clears the cache. Extension fallback preserves the original directory.

## Purpose

The resolver turns the fuzzy / imprecise paths that legacy databases store
(`/storage/usbdisk1/mikopbx/astspool/monitor/2021/06/16/15/file.mp3`) into real paths on the file
system (`/records/2021/06/16/15/file.mp3`).

The problem it solves: the path in the row was recorded on a machine whose layout no longer exists
— the disk was mounted elsewhere, the root prefix changed, the file was moved under a new root, or
the extension differs from what the row says. A plain `File.Exists(dbPath)` answers "no" for all of
those; the resolver instead *searches* for the file under a configured root and remembers how it
was found.

The component does not depend on the temp folder itself (no `ITempFolder`, no cleanup, no naming
strategy) — only on the file system, and even that through a seam (`IFileSystemService`) that can
be swapped for a fake.

## The contract — `IFilePathResolver`

```csharp
string? ResolvePath(string dbPath, bool asRelativePath = false);
```

- `dbPath` — the path as stored in the database.
- `asRelativePath` — when `true`, the result is returned relative to `ConfiguredPath` whenever the
  resolved path lies under that root.
- Returns the resolved system path, or `null` when the file cannot be located. A missing file is
  never an exception.

## DI registration — `Setup.cs`

```csharp
builder.Services.AddFilePathResolver("records", "/data/records",
    r => r.WithPossibleExtensions("mp3", "wav").WithDeepSearch(true));

// somewhere later:
var resolver = sp.GetRequiredKeyedService<IFilePathResolver>("records");
string? full = resolver.ResolvePath(dbPath);
string? rel  = resolver.ResolvePath(dbPath, asRelativePath: true);
```

| Call | Description |
|------|-------------|
| `services.AddFilePathResolver(name, configuredPath, configure?)` | Registers `IFilePathResolver` under `name` — one host can serve several named roots with different maps, extensions and search options. |
| `services.AddFilePathResolver(configuredPath, configure?)` | The same under the default key `Setup.DefaultName` (`"default"`). |
| `sp.GetRequiredKeyedService<IFilePathResolver>(name)` | Resolves the instance (a singleton per key). A bare `GetRequiredService<IFilePathResolver>()` does **not** resolve keyed services. |

- **Names must be unique**: a duplicate throws `InvalidOperationException` at registration; a
  null/whitespace `name` or `configuredPath` throws `ArgumentException`.
- **Registration is lazy**: the instance is built on first resolve, so a root that does not exist
  surfaces as `DirectoryNotFoundException` there — never at registration.
- `configure` runs once, when the instance is built, and is the same fluent chain as direct
  construction: `r => r.WithMap(...).WithPossibleExtensions(...).WithDeepSearch(true)`.
- **The file-system seam** resolves a keyed `IFileSystemService` first (per registration, keyed by
  the registration name), then a plain one, and falls back to the disk-backed default:

```csharp
services.AddKeyedSingleton<IFileSystemService>("records", new FakeFileSystem());
```

## Guides

- [Resolve paths, cache results and handle errors](Resolution.md)
