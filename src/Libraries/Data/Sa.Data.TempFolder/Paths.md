# Resolve paths and handle errors

[← Sa.Data.TempFolder](Readme.md) · [Русский](Paths-ru.md)

## API

| Member | Description |
|---|---|
| `Name` / `RootPath` | Registration key and the fully qualified root. |
| `CreateSubfolder(rel?)` | Creates a subfolder (parents included) — `rel` relative or absolute (inside the root). Without an argument the name comes from the naming strategy: `GuidV7` → `{FolderPrefix}{guid-v7:N}` (time-sortable, collision-free); `Date` → `{FolderPrefix}{FolderNameFormat}` (calls within one format bucket share the folder). |
| `WriteAsync(stream, path, ct)` | Writes a stream into a file — `path` relative or absolute (inside the root) — creating parents, and (debounced) activates the touched folder chain. Overwrites an existing file unless `OverwriteFiles = false`. When the source's remaining length is known (`CanSeek`), the target is preallocated to exactly that size. The copy is staged in a sibling temp file and renamed into place only when complete: a reader never observes a truncated target, and a failed or cancelled copy leaves an existing file exactly as it was (the staged partial is removed). Returns `(RelativePath, AbsolutePath)`. |
| `CopyFileAsync(src, subfolder?, ct)` | Copies an external file in — `subfolder` relative or absolute (inside the root); without a subfolder a fresh strategy-named one is built and the file keeps its own name (the name itself must pass the [path rules](#path-rules)). Same overwrite policy as `WriteAsync`. |
| `ReadAsync(path, loadStream, ct)` | Reads a file through the callback — `path` relative or absolute (inside the root). Returns `true` when a file was found and handed to `loadStream` (`false` when there is not — the callback is never invoked). The whole read is one activity against cleanup: a concurrent pass is cancelled instead of reading over a deletion. Only the open of the file may race a vanish; a `FileNotFoundException` raised by the callback itself propagates to the caller unchanged. On a writable instance a successful read also refreshes (debounced) the activity markers of the file's directory chain, exactly like a write — a folder that is only ever read from does not age out. Allowed on a read-only instance. |
| `DeleteFileAsync(path, ct)` | Deletes a single **file** — `path` relative or absolute (inside the root). Folders are never removed: a path that points at a directory throws `InvalidOperationException` (expired subfolders go through `CleanupExpiredAsync`, not here), and the file's subfolder is left in place until the pass ages it out. Returns `true` when a file existed and was removed, `false` when there is none (including when another caller already removed it). One activity against cleanup like the other operations; transient failures are retried (`Retry.Linear`, 3 attempts) and rethrown as `IOException` when exhausted. Read-write instances only. |
| `EnumerateFilesAsync(pattern, subfolder?, recursive?, ct)` | Asynchronously enumerates matching files, returns absolute paths. `subfolder` relative or absolute (inside the root); `pattern` is a pattern, not a path, so `*`/`?` are allowed there. Symbolic links and junctions are skipped — neither reported nor descended into, so every returned path really lives under the root. The whole enumeration is one activity against cleanup: the pass cannot delete folders out from under the walk. Directory separators in the pattern cause `ArgumentException`. |
| `CleanupExpiredAsync(ct)` | Runs one cleanup pass; returns the number of folders actually deleted (always 0 for a read-only instance; a candidate that vanished out-of-band is not counted). Yields to reads, writes, deletes and enumerations: cancelled (0) while one is in flight, interrupted when one starts mid-pass, folders with a pending activity touch skipped. |
| `EnsureAccessAsync(ct)` | Verifies the root: creates it when missing (read-write only), lists it, and runs a write/create/delete probe. |

Writes and copies stage content beside the destination. While a transfer is active, `EnumerateFilesAsync` and volume scans in this process omit its staging path. User files, including `*.tmp` and names like `.sa-<guid>.tmp`, remain visible. The active registry is local to this process and does not survive a crash.

## Path rules

Every path argument (`rel`, `path`, `subfolder`, `path`) goes through `PathGuard` before touching the filesystem:

- File names retain leading and trailing spaces on Unix. Windows rejects names ending in a space or period to avoid silently selecting another file.
- **Relative or absolute — both accepted.** An absolute path is used as-is; it must resolve to the root itself or to a location under it, otherwise `SecurityException`. Nothing is ever expanded: `~/…` is rejected, not rewritten to a home directory.
- **`..` is rejected as a segment on either separator, anywhere** — even `jobs/../jobs/42`, which would normalise to a path inside the root. No caller needs it in a temp path.
- **Injection-style characters are rejected** with `SecurityException`, before any normalisation:
  - ASCII control characters `0x00–0x1F` / `0x7F` (NUL truncation, `\t`, `\r`, `\n` …);
  - shell/glob metacharacters `` ~ < > | & ; ` $ ^ * ? " ' % `` — redirection, pipes, command chaining/substitution, variable & environment expansion, quote breaking, globbing, and percent-encoded traversal (`..%2f`);
  - a literal `\` on Unix (a Windows path or a shell escape smuggled into a Unix path);
  - Unicode format/control characters — zero-width space, bidi overrides (U+202E) and friends;
  - on Windows: a colon outside the `C:` drive spec (NTFS alternate data streams).
- **Normalisation still applies afterwards**: `Path.GetFullPath` + a separator-aware containment check, so a sibling directory sharing the root's name prefix (`/var/tmp/uploads_evil` vs root `/var/tmp/uploads`) is never mistaken for a child.
- `FolderPrefix` obeys the same rules (validated at resolve/host start — `OptionsValidationException`). The enumeration `pattern` is exempt: `*`/`?` belong to patterns.
- **Symlinks are not traversed.** A path is checked component by component, target included, for **every** operation — create, write, copy, read, delete, enumerate: if any existing component between the root and it is a symlink or junction, the operation fails with `SecurityException`. A link planted inside the root (`up_cache → /var/www`) can neither redirect a write or a folder creation to its target, nor make a delete unlink a file outside the root, nor leak a read from there. Recursive enumeration skips reparse points entirely, so the paths it returns always live under the root and a link cycle cannot hang the walk.

## Error Handling

| Situation | Behaviour |
|---|---|
| Path resolves outside the root (`..`, sibling-prefix, absolute outside) | `SecurityException`. |
| `..` segment or injection character in a path (`~`, `>`, shell metacharacters, control/invisible Unicode) | `SecurityException` — rejected even when the path would have stayed inside the root. See [Path rules](#path-rules). |
| Path passes through a symbolic link inside the root (create, write, copy, read, delete) | `SecurityException` — the link's target is never created in, written to, read from or deleted. |
| Absolute path argument that stays inside the root | Accepted like a relative one. |
| Operation on a read-only instance | `InvalidOperationException` for mutations — `ReadAsync` / `EnumerateFilesAsync` stay allowed. |
| Target file exists and `OverwriteFiles = false` | `IOException` from `WriteAsync` / `CopyFileAsync` — the original is left intact. |
| `ReadAsync` with no file at the path | Returns `false` — the callback is never invoked. A path pointing at a directory throws `InvalidOperationException`. |
| `ReadAsync` callback throws (e.g. `FileNotFoundException` of its own) | The exception propagates to the caller unchanged — only the open of *this* file reads "no file". |
| `WriteAsync` / `CopyFileAsync` fails or is cancelled mid-copy | The exception propagates; the staged partial is removed and the target is left as it was — an existing file is never truncated by a failed overwrite. |
| `DeleteFileAsync` with no file at the path | Returns `false`. A path pointing at a directory throws `InvalidOperationException`; a transient failure that survives the retries rethrows `IOException`. |
| Invalid options | `OptionsValidationException` at first resolve / host start — never at registration (includes a broken or injection-style `FolderNameFormat`). |
| Broken root at startup | `InvalidOperationException` from `EnsureAccessAsync`, failing host start. |
| Folder fails to delete after retries | `LogWarning`, counted as not deleted, the pass continues. |
| Cleanup pass starts while an operation is in flight | The pass is cancelled before selecting anything — returns 0, the next interval retries. |
| A read, write or delete arrives during a cleanup pass | The pass ends by cancellation at its next checkpoint (partial count returned); the operation proceeds after it unwinds. |
| A folder's debounced marker touch has not landed yet | The pass skips the folder — a just-accessed file is never deleted. |
| Strategy throws or returns an escaping path | Pass skipped (throw) or entry skipped (escape) with a log entry — never a crash. |
| `OnVolumeExceeded` handler throws | Caught and logged; the scan completes. |
| `OnFreeSpaceReached` handler throws | Caught and logged; the check completes. |
| Free-space probe fails (volume gone, permission denied) | Logged by the loop; retried at the next interval — the host stays up. |

## FilePathResolver

Companion component of this package, namespace `Sa.Data.TempFolder.FilePathResolver` — its own
folder, with a dedicated readme: [`FilePathResolver/Readme.md`](FilePathResolver/Readme.md)
([Russian version](FilePathResolver/Readme-ru.md)).

Resolves fuzzy / imprecise paths (as stored in a database) into real paths on the file system.
Every discovered mapping is cached per database path, so subsequent lookups are a dictionary
read plus a single file probe.

Public surface: `IFilePathResolver` (the DI service type), `FilePathResolver` (the default
implementation, fluent configuration included) and `IFileSystemService` (the disk seam; the
disk-backed `DefaultFileSystemService` stays `internal`).

Resolution cascade (first hit wins):

1. **Direct** — the database path is an absolute path that literally exists.
2. **Relative** — the path exists relative to `ConfiguredPath`.
3. **Incremental** — trailing components of the database directory are matched against
   directories under `ConfiguredPath`, innermost first — so a lost leading prefix
   (`/storage/usbdisk1/mikopbx/astspool/monitor/2021/06/16/15/file.mp3` →
   `<root>/2021/06/16/15/file.mp3`) still resolves.
4. **Deep search** (opt-in) — recursive search by file name. Hits are *not* cached:
   a file found anywhere in the tree carries no directory mapping.

| Method | Description |
|--------|-------------|
| `ResolvePath(string, bool asRelativePath = false)` | Resolves the database path, or returns `null` when the file cannot be located. Throws `ArgumentException` on null/whitespace. |
| `WithPossibleExtensions(params string[])` | Extensions tried during fuzzy search when the exact name misses (`"mp3"` and `".mp3"` are equivalent). |
| `WithDeepSearch(bool)` | Enables / disables recursive search by file name. |
| `WithForceSearch(bool)` | When enabled, every call re-runs the full cascade instead of reading the per-file cache. |
| `WithMap(string)` | Explicit global mapping applied before the cascade: database paths starting with `map` are looked up directly under `ConfiguredPath`. |
| `IsResolved` / `IsDeepSearch` / `IsForceSearchEnabled` | Current resolver state. |
| `Resolved` (event) | Raised once, when the first mapping is established. |

```csharp
var resolver = FilePathResolver.Create("/records")
    .WithPossibleExtensions("mp3", "wav")
    .WithDeepSearch(true);

// "/storage/usbdisk1/mikopbx/astspool/monitor/2021/06/16/15/has-root.mp3"
//   → /records/2021/06/16/15/has-root.mp3  (directory-suffix match)
string? full = resolver.ResolvePath(dbPath);
string? rel  = resolver.ResolvePath(dbPath, asRelativePath: true); // "2021/06/16/15/has-root.mp3"
```

### Registration (keyed, as `AddSaTempFolder`)

| Call | Description |
|------|-------------|
| `services.AddFilePathResolver(name, configuredPath, configure?)` | Registers `IFilePathResolver` under `name` — one host can serve several named roots. |
| `services.AddFilePathResolver(configuredPath, configure?)` | The same under the default key `Setup.DefaultName` (`"default"`, the resolver's `Setup` class in `Sa.Data.TempFolder.FilePathResolver`). |
| `sp.GetRequiredKeyedService<IFilePathResolver>(name)` | Resolves the instance — a bare `GetRequiredService<IFilePathResolver>()` does not resolve keyed services. |

- Registration names must be unique: a duplicate throws `InvalidOperationException` at
  registration; a null/whitespace `name` or `configuredPath` throws `ArgumentException`.
- Registration is lazy: a root that does not exist surfaces as `DirectoryNotFoundException`
  at first resolve — never at registration.
- `configure` runs once, when the instance is built, and is the same fluent chain as direct
  construction: `r => r.WithMap(...).WithPossibleExtensions(...).WithDeepSearch(true)`.
- The disk seam resolves a keyed `IFileSystemService` first (per registration), then a plain
  one, and falls back to the disk-backed default.

```csharp
builder.Services.AddFilePathResolver("records", "/data/records",
    r => r.WithPossibleExtensions("mp3", "wav").WithDeepSearch(true));

// somewhere later:
var resolver = sp.GetRequiredKeyedService<IFilePathResolver>("records");
string? full = resolver.ResolvePath(dbPath);
string? rel  = resolver.ResolvePath(dbPath, asRelativePath: true);
```

## Overview

`AddSaTempFolder` registers one (or several) keyed `ITempFolder` instances — a root directory plus the strategies and policies configured for it:

- **Path guard** — every path argument resolves through `PathGuard`: it may be relative or absolute, but the result must stay inside the root; `..` segments and injection-style characters (`~`, `>`, shell metacharacters, control/invisible Unicode) are rejected (`SecurityException`). A path that passes through a symbolic link or junction inside the root is rejected too — for every operation, deletion and reading included.
- **Age-based cleanup** — an expired top-level subfolder goes wholesale; a fresh one is descended into, and the same rule applies at every inner level, so date hierarchies (`yyyy/MM/dd/HH` …) shed their old day/hour folders while the year/month containers stay (prefix-filtered at the top level, budget-capped, oldest first, `Retry.Linear` on transient I/O errors). Loose files directly in the root are never touched.
- **Date naming** — `Naming = Date` names folders `{FolderPrefix}+{current time shaped by FolderNameFormat}` (any of `yyyy-MM-dd`, `yyyy-MM-dd/HH`, `yyyy/MM/dd`, `yyyy/MM/dd/HH`, `yyyyMMdd`, `yyyyMMdd/HH`, `yyyyMM/dd`, `yyyyMM/dd/HH` …) — a readable hierarchy the cleanup can age level by level. `GuidV7` stays the default.
- **Activity markers** refresh the directory and its ancestors on first access, coalesce repeated accesses for `TouchDebounce`, and flush pending updates on disposal.
- **Cleanup yields to reads, writes, deletes and enumerations** — an in-flight `WriteAsync` / `CopyFileAsync` / `ReadAsync` / `DeleteFileAsync` / `CreateSubfolder` / `EnumerateFilesAsync` cancels the cleanup pass: a pass never starts while an operation runs (it returns 0), one already running when an operation arrives ends by cancellation at its next checkpoint, and a folder whose debounced marker touch has not landed yet is skipped — a just-accessed file is never deleted.
- **Overwrite policy** — `WriteAsync` / `CopyFileAsync` replace an existing target by default; set `OverwriteFiles = false` to fail the write with `IOException` instead (the original stays intact).
- **Volume tracking** — an optional low-priority background scan (`ThreadPriority.BelowNormal`) measures the whole root, caches per-folder sizes keyed by the folder's last write time, and fires `OnVolumeExceeded` **edge-triggered** (once over the limit, once back under). The event only notifies — nothing is deleted because of the volume itself.
- **Free-space watching** — off by default; with `MinFreeSpace > 0` the service polls the free space of the root's volume (first check at host start, then every `FreeSpaceCheckInterval`, 24 h by default) and fires `OnFreeSpaceReached` **edge-triggered** when the reading reaches the limit.
- **Fail-fast startup** — the background service access-checks every root (create / list / write probe) before the loops start.
