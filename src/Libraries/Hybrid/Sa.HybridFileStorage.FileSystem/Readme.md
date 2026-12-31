# Sa.HybridFileStorage.FileSystem

[Русский](Readme-ru.md)

Local filesystem provider for `Sa.HybridFileStorage`. Stores files as physical files on disk, delegating every read, write and delete to a `Sa.Data.TempFolder` instance that owns the root, the path guard, the cleanup activity and the retry policy.

Start with a dedicated writable root. Keep the storage key stable and use [logical paths](../Sa.HybridFileStorage/Baskets.md) through Hybrid.

## Installation

```powershell
dotnet add package Sa.HybridFileStorage.FileSystem
```

## Quick Start

The provider is registered **by name**, because its root and I/O policy live on a temp folder registered under the same name. The callback receives the `IFileSystemStorageBuilder`: the options section comes from `FromConfiguration("…")`, the standard `Configure` / `PostConfigure` / `Validate` methods are reached through `Options(...)`, and the **mandatory** root/I-O channel is `TempFolder(...)`:

```csharp
using Sa.HybridFileStorage.FileSystem;

builder.Services.AddSaFileSystemFileStorage("documents", b => b
    .Options(ob => ob.Configure(options => options.Basket = "documents"))
    .TempFolder(tb => tb.Options(ob => ob.Configure(folder =>
    {
        folder.RootPath = @"C:\data\files";
    }))));
```

A storage without the `TempFolder(...)` channel throws `InvalidOperationException` at the
`AddSaFileSystemFileStorage` call — a filesystem storage with no root has nowhere to put a file.

The storage options pipeline runs in a fixed order — **`Configure` → `PostConfigure` → validate** — so a value normalised in post-initialisation is what validation sees.

## Guides

[Browse the guides on GitHub](https://github.com/dundich/Sa/tree/main/src/Libraries/Hybrid/Sa.HybridFileStorage.FileSystem)

- [Configure storage and validation](Registration.md)
- [Upload, download and delete files](Operations.md)
- [Protect paths and migrate BasePath](Access.md)

## License

MIT
