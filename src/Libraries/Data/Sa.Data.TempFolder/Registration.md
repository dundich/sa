# Configure roots and multiple instances

[← Sa.Data.TempFolder](Readme.md) · [Русский](Registration-ru.md)

## From configuration

```json
{
  "TempFolder": {
    "RootPath": "/var/tmp/uploads",
    "MaxAge": "06:00:00",
    "FolderPrefix": "up_",
    "CleanupInterval": "01:00:00",
    "TrackVolume": true,
    "MaxTotalSize": 10737418240
  }
}
```

```csharp
builder.Services.AddSaTempFolder("uploads", b => b.FromConfiguration("TempFolder"));
```

Scalar values bind from the section; `OnVolumeExceeded` and `OnFreeSpaceReached` are code-only channels and are never produced by configuration binding. Section binding runs first — after the `Defaults(...)` channel — so a `Configure` inside `Options(...)` always wins over configuration.

## Defaults

A component that registers a temp folder on the caller's behalf can seed a property on the lowest-precedence channel with `Defaults(...)`; both a value from the section and a code `Configure` override it, so a default never steals an explicit setting:

```csharp
builder.Services.AddSaTempFolder("uploads", b => b
    .Defaults(o => o.MaxAge = TimeSpan.FromDays(30))  // applied only when nothing else sets MaxAge
    .FromConfiguration("TempFolder"));
```

## Several instances

```csharp
builder.Services.AddSaTempFolder("uploads", b => b.FromConfiguration("TempFolder:Uploads"));
builder.Services.AddSaTempFolder("exports", b => b.Options(ob => ob.Configure(o => o.MaxAge = TimeSpan.FromMinutes(30))));

var uploads = sp.GetRequiredKeyedService<ITempFolder>("uploads");
var exports = sp.GetRequiredKeyedService<ITempFolder>("exports");
```

Each call gets its own named options instance (sections and `Configure` callbacks never stack across registrations). Registering the same name twice throws at registration time.

## Code overrides

```csharp
builder.Services.AddSaTempFolder("special", b => b
    .UseCleanupStrategy<EverythingExpiredStrategy>()  // wins over the Cleanup enum
    .UseNamingStrategy<JobFolderNameStrategy>());     // wins over the Naming enum
```

The overridden type is registered as one instance per registration (its dependencies resolve from the container) and mapped onto this instance's keyed strategy slot — a stateful strategy never leaks state across instances. Built-ins are selected by the `Cleanup` / `Naming` enums: `AgeBased` + `GuidV7` by default, or `AgeBased` + `Date` (with `FolderNameFormat`) when configured:

```csharp
builder.Services.AddSaTempFolder("byday", b => b.Options(ob => ob.Configure(o =>
{
    o.Naming = TempFolderNamingKind.Date;      // folders like "up_2026/10/08/14"
    o.FolderNameFormat = "yyyy/MM/dd/HH";      // any .NET date/time format
    o.FolderPrefix = "up_";                    // lands on the first segment
})));
```

The format is rendered with the invariant culture for the container's `TimeProvider` (local time), and its rendered shape is validated along with the prefix — a broken or injection-style format fails with `OptionsValidationException` at resolve/start.

## Options Reference

| Option | Default | Description |
|---|---|---|
| `RootPath` | `Path.GetTempPath()` | Root directory; relative values are resolved to a full path before validation. When it equals the system temp directory, `FolderPrefix` must be non-empty — an unscoped cleanup there would delete other processes' folders (validation fails otherwise). |
| `MaxAge` | 24 h | Age after which a subfolder is expired (see `AgeSource`). Must be positive while the cleanup is enabled; a zero is accepted with the cleanup off (no TTL). |
| `AgeSource` | `LastWriteTime` | `LastWriteTime` \| `CreationTime`. |
| `FolderPrefix` | `""` | Name prefix for generated folders **and** the cleanup filter (plain name — `.`/`..`, separators and [path-rule](Paths.md#path-rules) characters rejected). With `Naming = Date` it lands on the first segment of the date path (`up_` + `yyyy/MM/dd` → `up_2026/10/08`). Required (non-empty) when `RootPath` is the system temp directory. |
| `FolderNameFormat` | `yyyy-MM-dd` | .NET date/time format `Naming = Date` shapes folder names with — invariant culture, container's `TimeProvider`, local time. Works with any pattern (`yyyy-MM-dd/HH`, `yyyy/MM/dd`, `yyyyMMdd`, `yyyyMM/dd/HH` …); the rendered shape is validated with the prefix (broken format, `..`, rooted output → `OptionsValidationException`). |
| `OverwriteFiles` | `true` | `WriteAsync` / `CopyFileAsync` replace an existing target file; `false` → the write fails with `IOException` and the original stays intact. |
| `MaxFoldersPerPass` | 100 | Upper bound of deletions per cleanup pass; enforced by the instance, so it caps a custom strategy's output too. |
| `CleanupInterval` | 1 h | Background cleanup period per instance. |
| `CleanupEnabled` | `true` | Whether the instance deletes expired subfolders at all. `false` → no cleanup loop is started and `CleanupExpiredAsync` returns 0; volume tracking and the free-space check keep running. See [turning the cleanup off](Cleanup.md#turning-the-cleanup-off). |
| `VolumeScanInterval` | `0` | Independent volume-scan period; `0` = scan only before a cleanup pass. |
| `MinFreeSpace` | `0` | Minimum free bytes the root's volume should keep; `0` = the check is off and the volume is never probed. Positive → one check per `FreeSpaceCheckInterval`, firing `OnFreeSpaceReached` edge-triggered. |
| `FreeSpaceCheckInterval` | 24 h | Free-space check period; first check at host start. Must be positive while `MinFreeSpace > 0`; with the check off a zero is accepted (an explicit "not used"). |
| `ReadOnly` | `false` | See [Read-only mode](Cleanup.md#read-only-mode). |
| `TrackVolume` | `false` | Measure and cache folder sizes at all. |
| `MaxTotalSize` | `0` | Volume limit in bytes; `0` = off. Exceeding fires the event only. |
| `TouchDebounce` | 5 s | Quiet period before a file access (write or successful read) refreshes the activity markers of the touched folder chain (the file's own directory and every ancestor up to the root). |
| `Cleanup` | `AgeBased` | Built-in cleanup strategy, overridable with `UseCleanupStrategy<T>()`. |
| `Naming` | `GuidV7` | `GuidV7` \| `Date` (with `FolderNameFormat`), overridable with `UseNamingStrategy<T>()`. |
| `OnVolumeExceeded` | `null` | Code-only edge-triggered volume event; never bound from configuration. |
| `OnFreeSpaceReached` | `null` | Code-only edge-triggered free-space event; never bound from configuration. |

Timer delays are limited to 4,294,967,294 ms. Nonzero periodic intervals must be at least 1 ms.

Validation is an explicit `IValidateOptions` (`ValidateOnStart()`), not `ValidateDataAnnotations()` — the latter is `RequiresUnreferencedCode` (IL2026) and would break Native AOT.
