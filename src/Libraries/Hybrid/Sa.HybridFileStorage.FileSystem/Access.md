# Protect paths and migrate BasePath

[← Sa.HybridFileStorage.FileSystem](Readme.md) · [Русский](Access-ru.md)

## Overview

The filesystem provider registers an `IFileStorage` backed by the local file system. Files are stored under the root of a keyed `Sa.Data.TempFolder` instance using the structure:

```
{RootPath}/{Basket}/{TenantId}/{FileName}
```

The storage itself only maps a File ID to that relative path and shapes the result. The root, the path guard, the cleanup activity marker and the transient-I/O retries are the temp folder's — the provider no longer opens `FileStream`s or calls `File.Delete` directly.

Key characteristics:
- **Path guarding** — every path is resolved against the temp-folder root; traversal and injection-style characters are rejected
- **Cleanup lifetime** — files live under a temp-folder instance with an age-based cleanup (30 days by default; see below)
- **Preallocated writes** — the temp folder preallocates the target file when the source length is known
- **Retries** — transient `IOException` / `UnauthorizedAccessException` failures are retried by the temp folder

## Security

The provider protects against directory traversal and injection attacks through the temp folder's
path guard:

1. **Path sanitisation** — leading `/` or `\` characters in `FileName` are stripped; separators are normalised, so a nested name is a set of directories under the tenant
2. **Root containment** — every resolved file path must land inside `{RootPath}/{Basket}` (a sibling basket that only shares the name prefix does not belong to this storage). Attempts to escape via `..` are rejected with `SecurityException`
3. **Injection rejection** — `~`, shell/glob metacharacters (`< > | & ; ` $ ^ * ? " ' %`), control and invisible Unicode characters are rejected with `SecurityException`
4. **Portable names** — reserved Windows device names (`CON`, `PRN`, `AUX`, `NUL`, `CONIN$`, `CONOUT$`, `COM0`–`COM9`, `LPT0`–`LPT9`, with or without an extension) and segments ending with a dot are rejected with `SecurityException`, on every platform: Windows would resolve the former to a device and alias the latter to another file, so `report.txt.` would silently share a file with `report.txt`
5. **Deterministic paths** — File IDs map to relative paths without resolution, preventing symlink-based attacks

```csharp
// Safe — leading separators are dropped, the directories below them are kept
new UploadFileInput { FileName = "/api/files/var/www/report.pdf" }
// Creates: {RootPath}/documents/1/api/files/var/www/report.pdf
// File ID: fs://documents/1/api/files/var/www/report.pdf

// Blocked — directory traversal detected
// fileName = "../../../etc/passwd" → throws SecurityException

// Blocked — injection-style character (query-string percent)
// fileName = "file%name.txt" → throws SecurityException
```

## Error Handling

| Scenario | Behavior |
|----------|----------|
| `IsReadOnly = true` + upload/delete | Throws `HybridFileStorageWritableException` |
| `TempFolderOptions.ReadOnly = true` + upload/delete | Throws `InvalidOperationException` (the temp folder owns the switch; set `FileSystemStorageOptions.IsReadOnly` too so the hybrid chain skips this storage) |
| File not found during download/delete | Returns `false` (no exception) |
| Path points at a directory during download/delete | Throws `InvalidOperationException` |
| `IOException` / `UnauthorizedAccessException` on delete | Retried by the temp folder; returns `false` if all retries fail |
| Permission failure on upload | Throws `UnauthorizedAccessException` from the temp folder (not retried away) |
| Path escape or injection attempt | Throws `SecurityException` |
| Reserved device name (`NUL`, `COM1`, …) or a segment ending with a dot | Throws `SecurityException` |
| Malformed or foreign File ID | `CanProcess` returns `false`; download/delete return `false`, `GetMetadataAsync` returns `null` |
| Invalid options | Throws `OptionsValidationException` at host start (`ValidateOnStart`) or on first resolve |

## Migrating from `BasePath`

`FileSystemStorageOptions.BasePath` was removed: the root now lives on the temp folder behind the
mandatory `TempFolder(...)` channel. To keep existing File IDs valid, point the new root at the old
value:

```csharp
// Before
builder.Services.AddSaFileSystemFileStorage(o => o.Options(ob => ob.Configure(x =>
{
    x.BasePath = @"C:\data\files";
    x.Basket = "documents";
})));

// After
builder.Services.AddSaFileSystemFileStorage("documents", b => b
    .Options(ob => ob.Configure(x => x.Basket = "documents"))
    .TempFolder(tb => tb.Options(ob => ob.Configure(folder =>
        folder.RootPath = @"C:\data\files"))));
```

`FileSystemStorageOptions.BufferSize` was also removed — the temp folder owns the copy buffer
(81920 bytes). The registration is now named-only: every existing
`AddSaFileSystemFileStorage(configure)` call needs a name and a `TempFolder(...)` channel.
