# Configure storage and validation

[← Sa.HybridFileStorage.FileSystem](Readme.md) · [Русский](Registration-ru.md)

Register the provider on `IServiceCollection` or inside `AddSaHybridFileStorage`. Choose one registration path per instance.

```csharp
using Sa.HybridFileStorage;
using Sa.HybridFileStorage.FileSystem;

services.AddSaHybridFileStorage(h => h
    .AddSaFileSystemFileStorage("files", b => b.TempFolder(t => t.FromConfiguration("TempFolder"))));
```

## Pre-initialisation (Configure)

`Configure` runs first and receives the raw values:

```csharp
builder.Services.AddSaFileSystemFileStorage("documents", b => b
    .Options(ob => ob.Configure(options => options.Basket = "documents"))
    .TempFolder(tb => tb.Options(ob => ob.Configure(folder => folder.RootPath = @"C:\data\files"))));
```

## Post-initialisation (PostConfigure)

`PostConfigure` runs after every `Configure` and before validation. The registration already trims `StorageType` / `Basket`; anything you add here runs after that, so it sees normalised values:

```csharp
builder.Services.AddSaFileSystemFileStorage("documents", b => b
    .Options(ob => ob.Configure(options => options.Basket = "documents")
        .PostConfigure(options => options.IsReadOnly = false))
    .TempFolder(tb => tb.Options(ob => ob.Configure(folder => folder.RootPath = @"C:\data\files"))));
```

## From configuration

Pass the sections via `FromConfiguration`; the storage options and the temp-folder options bind from `IConfiguration`:

```csharp
// appsettings.json
// {
//   "FileSystemStorage": { "Basket": "documents" },
//   "TempFolder":        { "RootPath": "C:\\data\\files", "MaxAge": "30.00:00:00" }
// }

builder.Services.AddSaFileSystemFileStorage("documents", b => b
    .FromConfiguration("FileSystemStorage")
    .TempFolder(tb => tb.FromConfiguration("TempFolder")));
```

The section binds in a fixed slot **before** the `Options(...)` actions replay, so their `Configure` has the last word when both are used.

## Several storages in one host

Each call registers one storage under its own name; different names are independent, so one host can
run several filesystem roots. Repeating a name throws `InvalidOperationException` — the name keys the
storage, its named options instance and its temp folder:

```csharp
var documents = sp.GetRequiredKeyedService<IFileStorage>("documents");
var uploads   = sp.GetRequiredKeyedService<IFileStorage>("uploads");
```

The unkeyed `IFileStorage` registration stays as an alias of the last registered storage, so
`sp.GetRequiredService<IFileStorage>()` keeps working for the single-storage case (and for
`IHybridFileStorage`, which enumerates the unkeyed registrations only).

A blank or missing `RootPath`, or one pointing at the system temp directory, surfaces as
`OptionsValidationException` — at host start (`ValidateOnStart()`) or at first resolve in a container
built by hand — rather than on the first upload.

## Options Reference

### FileSystemStorageOptions

One mutable type, served by the options pipeline. Every property is bindable and settable, and the
same instance is what the storage is constructed from — there is no second settings type and no
copy step that could drop a property. The storage root and the file-I/O policy now live on
`TempFolderOptions`, reached through the mandatory `TempFolder(...)` channel.

| Property | Description | Default |
|----------|-------------|---------|
| `Basket` | Container name appended to the root | `"share"` |
| `StorageType` | Scheme prefix in File ID | `"fs"` |
| `IsReadOnly` | Prevent write/delete operations | `false` |

`FileSystemStorageOptions.DefaultStorageType` and `FileSystemStorageOptions.DefaultBasket` are
exposed as constants. The defaults live on the type itself, so binding a partial configuration
leaves the rest intact.

### TempFolderOptions (the storage root)

The `TempFolder(...)` channel configures the keyed `ITempFolder` the storage reads and writes
through. The properties that matter to a filesystem storage:

| Property | Description | Default |
|----------|-------------|---------|
| `RootPath` | Root directory of the storage; **must not** be blank or the system temp directory itself (a subdirectory of it is accepted but the OS may wipe it) | `Path.GetTempPath()` (rejected) |
| `MaxAge` | Age after which the cleanup strategy removes an expired subfolder | **30 days** (storage default) |
| `CleanupEnabled` | Whether the storage's temp folder deletes expired subfolders at all | `true` |
| `OverwriteFiles` | Whether an existing file is replaced on write | `true` |
| `ReadOnly` | Rejects every mutation in the temp folder. Independent of `FileSystemStorageOptions.IsReadOnly` — see below | `false` |
| `TouchDebounce` | Debounce before a write refreshes the folder's activity marker | 5 seconds |

`FileSystemStorageOptions.IsReadOnly` and `TempFolderOptions.ReadOnly` are two switches for one
intent: the storage reports `IsReadOnly` to `HybridFileStorage` (which skips it when choosing a
target for a write), while the temp folder enforces it on the disk. Set both when a storage must
not change — with only the storage flag set, `HybridFileStorage` skips the storage but its files are
still cleaned up by age; with only the temp-folder flag set, the hybrid chain still picks the
storage for a write and the write then fails with `InvalidOperationException`.

`Sa.HybridFileStorage.FileSystem` raises a storage's `MaxAge` from the temp-folder default of 24
hours to **30 days**, because storage files are meant to outlive a scratch folder. A section value
or a code `Configure` that sets `MaxAge` still wins.

`CleanupEnabled = false` (through the same `TempFolder(...)` channel) turns the deletion off: the
storage keeps working, but nothing is ever cleaned up — use it when the files' lifetime is managed
elsewhere. The volume tracking and the free-space check keep running: they only report.

Validation runs after post-configuration and enforces:

| Requirement | Applies to |
|-------------|------------|
| `StorageType` at most 10 characters, no `:`, `/` or `\` | `StorageType` |
| `Basket` 3-63 characters, starts with a letter or `_`, no path separator | `Basket` |
| `RootPath` set and not the system temp directory itself | `TempFolderOptions` |

### Adding your own validation

```csharp
builder.Services.AddSaFileSystemFileStorage("documents", b => b
    .Options(ob => ob.Configure(options => options.Basket = "documents")
        .Validate(options => options.StorageType == "fs", "Only the 'fs' scheme is supported."))
    .TempFolder(tb => tb.Options(ob => ob.Configure(folder => folder.RootPath = @"C:\data\files"))));
```

Your rule runs in addition to the built-in checks; all failures are reported together in the
resulting `OptionsValidationException`.
