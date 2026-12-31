# Sa.Data.TempFolder

[Русский](Readme-ru.md)

Temporary directory management: path-guarded subfolders under a root, debounced activity marking of written folders, age-based background cleanup, low-priority volume tracking with an edge-triggered limit event, and optional free-space watching. Native AOT-safe, keyed multi-instance registration.

Use a dedicated writable directory for the first run. The same key (`uploads`) identifies the folder at registration and resolution.

## Installation

```powershell
dotnet add package Sa.Data.TempFolder
```

## Quick Start

```csharp
using Sa.Data.TempFolder;

builder.Services.AddSaTempFolder("uploads", b => b.Options(ob => ob.Configure(options =>
{
    options.RootPath = "/var/tmp/uploads";
    options.MaxAge = TimeSpan.FromHours(6);
    options.FolderPrefix = "up_";
})));
```

Resolve it as a keyed service (a bare `GetRequiredService<ITempFolder>()` does **not** resolve keyed services):

```csharp
var temp = sp.GetRequiredKeyedService<ITempFolder>("uploads");

var jobDir = temp.CreateSubfolder("jobs/42");
var (relative, absolute) = await temp.WriteAsync(stream, "jobs/42/payload.bin", ct);
var found = await temp.ReadAsync("jobs/42/payload.bin", async (s, ct) => await s.CopyToAsync(output, ct), ct);
var removedFile = await temp.DeleteFileAsync("jobs/42/payload.bin", ct);
await foreach (var file in temp.EnumerateFilesAsync("*.part", "jobs", recursive: true, ct)) { … }
var removed = await temp.CleanupExpiredAsync(ct);
```

The `configure` callback receives the `ITempFolderBuilder`: the section comes from `FromConfiguration("…")`, lowest-precedence per-registration defaults from `Defaults(…)`, and the standard `Configure` / `PostConfigure` / `Validate` methods are reached through `Options(...)` — there is no bespoke options overload.

## Atomic file transfers

Check `folder is ITempFolderTransfers transfers` on the keyed `ITempFolder`.
`CreateNewAsync` preserves an existing destination and leaves the input stream open.
Use `transfers.CanTransferTo(target)` to check implementation compatibility. For a transfer within one folder, pass that folder as `target`. The result contains both destination paths.

```csharp
var options = new FileTransferOptions
{
    Mode = FileTransferMode.Move,
    WriteMode = FileTransferWriteMode.CreateNew,
    ExpectedSource = new FileStamp(size, lastModifiedAt)
};
var (relative, absolute) = await transfers.TransferAsync(
    "incoming/item.bin", target, "ready/item.bin", options, cancellationToken);
```

The default operation copies using the target folder's overwrite policy. If overwrites are disabled, a conflict throws `DestinationExistsException` with the absolute `DestinationPath`. Moves require an atomic rename and can fail across volumes.

The optional `CheckAccess` callback runs before copying and before final validation and publication, outside the publication lock. It may run more than once. Throw to veto publication. When supplied, `ExpectedSource` checks the length and UTC modification time again before rename. Changes preserving both values are undetectable by this check.

Copies use cancellable asynchronous I/O into a sibling temporary file. The copy keeps the last write time, Unix permissions subject to the process umask, and the Windows read-only, hidden, archive and system attributes. Cancelling before publication leaves the existing destination intact.

The access check and the atomic rename are separate operations. After an overwrite move, a surviving source path causes an `IOException`. This includes the case where two hard links refer to one file. The library never attempts a second deletion, since another process may have recreated the source.

## Guides

[Browse the guides on GitHub](https://github.com/dundich/Sa/tree/main/src/Libraries/Data/Sa.Data.TempFolder)

- [Configure roots and multiple instances](Registration.md)
- [Limit disk usage and clean up folders](Cleanup.md)
- [Resolve paths and handle errors](Paths.md)
