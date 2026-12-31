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

Planning and execution check the range, HASH children, indexes and owned sequences for conflicting relation names. A conflict under `ArchiveCollisionMode.Fail` yields `Blocked` with reason `archive_collision`. The period consumes no budget and contributes nothing to `EligibleBytes`.

`RenameExisting` can rename a previous archive and its indexes to `{name}{separator}prev$N` only when the table comment matches its OID, source root, branch and period and the HASH tree is intact. Unrelated conflicts and older archives without the `sa-archive1` marker block the move. Review those objects manually and free the conflicting names before retrying. Planning never renames objects.

Cleanup checks names and selects replacement names before taking `ACCESS EXCLUSIVE` on the live parent. It rechecks the catalog and guards under lock. Ordinary `DETACH PARTITION`, schema moves, the archive comment and deletion of the live registry entry commit together. A failure rolls back the entire operation, including any renames. The 80 ms lock timeout limits each lock wait. It does not bound how long locks are held.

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

## Concurrent detach before drop

For unguarded `DropAfter` ranges, opt in to reduce contention on the live parent.

```csharp
pg.WithCleanup(c =>
{
    c.RetirementStrategy = PartitionRetirementStrategy.DetachConcurrently;
    c.DropDelay = TimeSpan.FromSeconds(5);
});
```

The existing transactional `PartitionRetirementStrategy.Drop` remains the default.
When using `DetachConcurrently`, the delay defaults to five seconds per range.
Use `TimeSpan.Zero` to drop immediately after detach. Archives and ranges with a
local or module-wide `IPartitionCleanupGuard` keep their existing transactional
checks and DDL. The standalone `PartitionDdl.DropRangeSql` generator is unchanged.

For standalone RANGE tables without a guard or retention policy, call
`PartitionDdl.DetachCompletedRangesAsync(database, cutoff, limit, dropDelay, cancellationToken)`.
Supply the UTC cutoff and drop limit. The method opens its own sessions and resumes interrupted work.

Use PostgreSQL 14+, a session-affine connection outside an ambient transaction,
DDL privileges and permission to create a journal table in the schema. A DEFAULT
partition on the parent produces `Blocked` with reason `default_partition`.
See [ALTER TABLE](https://www.postgresql.org/docs/15/sql-altertable.html).

1. Cleanup verifies the range and records intent in `__sa_partition_retirements`.
   `PlanCleanupAsync` is read-only.
2. `DETACH PARTITION CONCURRENTLY` runs as a standalone command. A detached table
   disappears from parent queries but continues to occupy space until `DROP TABLE`.
3. The worker persists a deadline using the database clock. During the delay it
   holds one connection and a session advisory lock without an open transaction.
   Competing concurrent retirements in the same database return `Blocked` with
   reason `retirement_busy`.
4. Under a lock on the detached table, cleanup rechecks the OID, ownership stamp
   and tree structure. The drop and both registry deletions commit atomically.
   Only a committed drop counts toward `Dropped`.

After cancellation or restart, repeat `CleanAsync` with the same strategy and
retention policy, or let the next scheduled cleanup run. A pending detach resumes
with `FINALIZE`. A detached table waits only until the stored deadline. If no
deadline was recorded yet, the full delay applies. Cleanup refuses unrelated
detached tables and replacements. Keep the journal intact and finish outstanding
retirements before switching strategies.
