# Limit disk usage and clean up folders

[← Sa.Data.TempFolder](Readme.md) · [Русский](Cleanup-ru.md)

## Cleanup

One pass = strategy selection → guarded deletion:

1. The strategy (`AgeBased` by default) selects subfolders whose age exceeds `MaxAge`, oldest first across all levels. The age comes from `AgeSource`: `LastWriteTime` (default — refreshed by the debounce on writes) or `CreationTime`. The per-pass budget (`MaxFoldersPerPass`) is enforced by the instance: a built-in strategy already caps its list, and a custom one returning more is truncated to the first `MaxFoldersPerPass` entries — oldest first is what leaves the freshest expired folders for the next pass.
2. **The descent rule:** an expired **top-level** subfolder (filtered by `FolderPrefix`) goes wholesale with everything inside it; a top-level subfolder that is still fresh is descended into, and the same rule applies at every inner level recursively. That is what makes date hierarchies work — `2026` stays for a year while its long-old months inside are shed, and an expired month takes its days with it without anyone walking them first. The prefix filter applies to top-level folders only (nested folders are the instance's own structure — re-filtering them by prefix would exempt every inner level); a non-prefixed top-level folder is skipped *and not descended into*. The descent stops at depth 16 and skips folders that vanish or turn unreadable mid-pass. A symlinked (or junction) folder is skipped entirely — neither selected nor descended into: its content belongs to the link's target, which may live anywhere on disk, and deleting a candidate *inside* it would delete in the target's tree.
3. The instance re-validates every returned path against the root (a hostile strategy cannot escape), deletes with `Retry.Linear` (3 attempts, transient `IOException` / `UnauthorizedAccessException` only) and counts the result.
4. **The pass yields to file activity.** A `WriteAsync` / `CopyFileAsync` / `ReadAsync` / `DeleteFileAsync` / `CreateSubfolder` / `EnumerateFilesAsync` in flight (or a pending marker walk) cancels the pass outright — it returns 0 and the next interval retries. A read, write or delete arriving mid-pass cancels the pass token instead: the deletion ends by cancellation at its next checkpoint, and the operation proceeds the moment the pass unwinds. A folder whose debounced touch has not landed yet is skipped explicitly — a file accessed moments ago is never taken together with its folder.

Deleted → `LogInformation`; a folder that survives the retries → `LogWarning`, the pass continues. Files directly in the root are out of scope.

### Turning the cleanup off

`CleanupEnabled = false` switches deletion off entirely: the background service starts no cleanup loop, and `CleanupExpiredAsync` returns 0 without touching the disk. The instance stays fully writable (writes are allowed) — unlike [read-only](#read-only-mode), which refuses writes too.

```csharp
builder.Services.AddSaTempFolder("uploads", b => b.Options(ob => ob.Configure(o =>
{
    o.CleanupEnabled = false; // the folder's lifecycle belongs to someone else
})));
```

What does **not** change: the volume tracking and the free-space check — they only report and never delete, so their loops keep running and `OnVolumeExceeded` / `OnFreeSpaceReached` keep firing. A manual `CleanupExpiredAsync` call also still measures the volume first and only then returns 0, so even with the default `VolumeScanInterval = 0` (scan only before a cleanup pass) the limit stays watched and the event keeps firing.

While the cleanup is off, its knobs (`MaxAge`, `MaxFoldersPerPass`, `CleanupInterval`) are not read: a zero is accepted there (an explicit "not used"), a negative value is an error either way. `MaxAge = 0` with the cleanup **enabled** is a validation error: zero would mean "everything is expired", and the first pass would wipe the root.

## Debounced activity marking

With `AgeSource=LastWriteTime` an actively accessed folder (written to or read from) must not look expired — at **any** level of the hierarchy. After every write or successful read one timer per touched folder (the accessed file's own directory) is armed: further accesses within `TouchDebounce` (default 5 s) re-arm it, and only a quiet period of that length sets `LastWriteTimeUtc` = "now" — for that directory **and every ancestor up to (excluding) the root**, one level at a time. The chain matters because overwrites alone never move a directory's mtime, and because the nested cleanup ages intermediate levels too: a file landing in `up_2026/10/08/14/f.bin` keeps `14`, `08`, `10` and `up_2026` fresh. The instance root itself is never touched. Pending touches are dropped on dispose (the folders simply stay older — the safe direction). The walk itself rides the same exclusion as reads, writes and deletes — a cleanup pass can never overlap it — and the pending entry clears only after the walk has landed; that is exactly what lets cleanup tell "just accessed, spare it" (skip) from "quiet for ages, take it" (delete).

## Volume tracking

Off by default: with `TrackVolume=false` the volume is never computed and `MaxTotalSize` is inert. When on (and `MaxTotalSize > 0`):

- The measurement runs on a dedicated background thread at `ThreadPriority.BelowNormal`, so walking a large tree never preempts request work.
- Per-folder sizes are cached by the folder's last write time; only touched or modified folders are re-walked. Symbolic links are never followed or counted — top-level or nested — so a planted link cannot inflate the total with someone else's bytes, and a link cycle cannot spin the walk.
- The scan runs **before every cleanup pass**, plus its own interval when `VolumeScanInterval > 0` (default `0` = scan only before cleanup).
- `OnVolumeExceeded` is edge-triggered: it fires once when the total crosses `MaxTotalSize` and once when it falls back under — never repeatedly while the state holds. A first reading already under the limit stays silent (there is no transition to announce); a first reading over the limit fires at once. The transition is also logged (`Warning` / `Information`). Handler exceptions are caught and logged. **Nothing is deleted because of the volume** — cleanup stays age-based; the event is for the subscriber (metrics, admin action, adaptive throttling). Writes and deletions performed through the instance invalidate the affected cache entry immediately: a deep change never moves the top-level folder's stamp, and overwriting a file moves no stamp at all, so the next scan re-measures instead of serving the pre-change total.

```csharp
options.OnVolumeExceeded = e =>
    metrics.TempExceeded(e.Name, e.TotalSize, e.MaxTotalSize, e.Exceeded);
```

## Free space

Off by default: with `MinFreeSpace = 0` (the default) the volume is never probed. When a limit is set, the background service runs one check per instance:

- **The probe is a single volume stat** (`DriveInfo` against the root's volume — on Unix the root path itself, so the reading stays on its actual mount; on Windows the drive root). No tree walk, no thread; a probe failure (volume gone, permission denied) is logged by the loop and retried at the next interval.
- **The schedule** is `FreeSpaceCheckInterval` (24 h by default): the first check runs right at host start — an already-tight volume must surface immediately, not after a day — then once per interval.
- `OnFreeSpaceReached` is edge-triggered like `OnVolumeExceeded`: it fires once when the reading drops to or below `MinFreeSpace` (`Reached = true`) and once when it climbs back above (`Reached = false`) — never repeatedly while the state holds, so a daily poll cannot spam the subscriber. A first reading *above* the limit stays silent (nothing has been reached yet); a first reading already *at* the limit fires at once. Transitions are logged (`Warning` / `Information`); handler exceptions are caught and logged. **Nothing is deleted because of the free space** — the event is for the subscriber (metrics, alerts, draining the folder).

```csharp
builder.Services.AddSaTempFolder("uploads", b => b.Options(ob => ob.Configure(o =>
{
    o.MinFreeSpace = 5L * 1024 * 1024 * 1024; // 5 GiB
    o.OnFreeSpaceReached = e =>
        alerts.TempFreeSpace(e.Name, e.AvailableFreeSpace, e.MinFreeSpace, e.Reached);
})));
```

## Background service

One `TempFolderCleanerHost` per service collection walks **all** registrations:

- **At start** — `EnsureAccessAsync` for every instance; a broken root fails host startup with a clear message instead of surfacing at first use.
- **Then** — one cleanup loop per instance (`CleanupInterval`, first pass after one interval) and, when configured, one volume-scan loop (`VolumeScanInterval`, first pass immediately) and one free-space loop (`FreeSpaceCheckInterval`, first pass immediately). The cleanup loop is started only while the cleanup is enabled (`CleanupEnabled`) — a disabled cleanup deletes nothing, while the volume-scan and free-space loops keep running. Pass failures are logged and never bring the host down; all delays use the container's `TimeProvider`, so tests can virtualise the schedule.

## Read-only mode

`ReadOnly=true` puts the instance into read mode:

- `CreateSubfolder` / `WriteAsync` / `CopyFileAsync` / `DeleteFileAsync` throw `InvalidOperationException` — reading (`ReadAsync`) and enumeration keep working, they mutate nothing.
- `CleanupExpiredAsync` returns `0`, and the background service **ignores** the instance entirely — no cleanup, no volume scan, no event, no free-space check.
- Startup validation then checks only that the root exists and can be listed (it is never created).
- Not the same as a [disabled cleanup](#turning-the-cleanup-off): read-only refuses writes as well, while `CleanupEnabled = false` leaves the instance fully writable.
