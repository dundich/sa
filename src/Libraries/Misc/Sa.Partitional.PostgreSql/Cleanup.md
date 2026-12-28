# Cleanup plans, limits and results

[← Sa.Partitional.PostgreSql](Readme.md) · [Русский](Cleanup-ru.md)

Start with the [example tables](Layouts.md). Data stays indefinitely without `DropAfter` or `ArchiveAfter`. Time-based cleanup skips pure LIST tables. Preview is available even with background cleanup disabled.

## 1. Inspect planned actions and sizes

```csharp
using Sa.Partitional.PostgreSql;

const string table = "public.events";
await foreach (var item in manager.PlanCleanupAsync(table, ct))
    Console.WriteLine($"{item.Partition} {item.Action} {item.Bytes} {item.Reason}");

var stats = await manager.GetStatisticsAsync(table, ct);
Console.WriteLine($"{stats.PartitionCount} {stats.DataBytes} {stats.IndexBytes}");
Console.WriteLine($"{stats.Blocked} {stats.EligibleBytes} {stats.Oldest}");
```

`Drop` removes a leaf, `Archive` moves it to another schema. `Blocked` means a check prevented retirement. See `Reason` for a `Skip`. `Bytes` may be unknown. `EligibleBytes` estimates volume before run limits. Statistics may repeat guard checks.

With `ArchiveCollisionMode.Fail`, an existing archive target yields `Blocked` with reason `archive_collision`. The period consumes no budget and contributes nothing to `EligibleBytes`. With `RenameExisting`, the plan reports `Archive` and only execution renames the older copy.

## 2. Set limits during registration

```csharp
pg.WithCleanup(c =>
{
    c.AsBackgroundJob = false;
    c.MaxPartitionsPerRun = 20;
    c.MaxBytesPerRun = 50L * 1024 * 1024 * 1024;
    c.MaxRunDuration = TimeSpan.FromMinutes(2);
});
```

All three limits default to `null`. Drop and archive share a budget. A byte cap skips leaves of unknown size or larger than the remainder. A leaf larger than the entire budget will keep getting skipped. The time limit stops new work from starting.

## 3. Execute after review

```csharp
var result = await manager.CleanAsync(table, ct);
Console.WriteLine($"{result.Dropped} {result.Archived} {result.Blocked} {result.Skipped}");
Console.WriteLine($"{result.Failed} {result.LimitReached} {result.FreedBytes} {result.Duration}");
```

`FreedBytes` estimates the pre-drop size of removed objects. Archives still occupy storage. On failure check `PartitionCleanupResult.FromException(ex)` for a partial report. Call `CleanAsync(ct)` once for a shared budget across all tables. Each targeted call starts a separate run.

Attach a custom check with `.GuardWith(guard)`. In `IPartitionCleanupGuard.EvaluateAsync` use `context.Transaction` without committing it. Only read when `context.IsPlan` is true. Recheck eligibility in the DDL transaction during execution.
