# Partition maintenance in 0.23

The layout is explicit. A terminal LIST never expires. A RANGE has unlimited retention until a table policy is declared. Changing a tree on existing data requires a separate migration. Keep the existing key type and period when upgrading in place.

```csharp
services.AddSaPartitional("sales", pg => pg
    .WithConnectionString(connectionString)
    .WithTables((_, tables) => tables.AddSchema("public", schema =>
    {
        schema.AddTable("documents", "id uuid", "tenant_id int")
            .PartitionByList("tenant_id").WithBranches([42], [100]);
        schema.AddTable("audit", "id uuid", "ts bigint")
            .PartitionByRange("ts", PgPartBy.Month).PreCreate(2)
            .ArchiveAfter(TimeSpan.FromDays(180)).ToSchema("cold");
        schema.AddTable("events", "id uuid", "tenant_id int", "category text", "ts bigint")
            .PartitionByList("tenant_id").ThenByList("category")
            .ThenByRange("ts", PgPartBy.Day).PreCreate(7)
            .ForActiveBranches(path => activeTenants.Contains((long)path.Span[0]))
            .WithAutovacuum(0.05m, 0.02m)
            .DropAfter(TimeSpan.FromDays(30))
            .WithBranches([42, "orders"], [100, "orders"]);
    }))
    .WithCleanup(cleanup =>
    {
        cleanup.AsBackgroundJob = true;
        cleanup.MaxPartitionsPerRun = 20;
        cleanup.MaxBytesPerRun = 50L * 1024 * 1024 * 1024;
        cleanup.MaxRunDuration = TimeSpan.FromMinutes(2);
    }));

var manager = provider.GetRequiredKeyedService<IPartitionManager>("sales");
await manager.MigrateAsync("documents", ct);
await manager.EnsureListAsync("documents", [100], ct);
await manager.EnsureRangeAsync("events", now, [100, "orders"], ct);
await manager.EnsureRangeAsync("audit", now, ct);
await foreach (var item in manager.PlanCleanupAsync(ct))
    Console.WriteLine($"{item.Table} {item.Partition} {item.Action} {item.Bytes} {item.Reason}");
var stats = await manager.GetStatisticsAsync("public.events", ct);
try
{
    var report = await manager.CleanAsync("events", ct);
    Console.WriteLine($"{report.Dropped} {report.Archived} {report.Blocked} {report.Skipped} " +
        $"{report.Failed} {report.LimitReached} {report.FreedBytes} {report.Duration}");
}
catch (Exception error)
{
    Console.WriteLine(PartitionCleanupResult.FromException(error));
    throw;
}
```

* Replace implicit daily partitioning with PartitionByDay("created_at") or ThenByRange("created_at", PgPartBy.Day). The period and column are mandatory. PartitionLayout.Range is null for pure LIST. WithBranches accepts complete LIST paths, a cancellation-aware asynchronous function, or IPartTableMigrationSupport. Pure RANGE needs no branches. Use schema-qualified names when a bare name is ambiguous.
* PreCreate(0) covers this UTC period only. PreCreate(n) adds n real periods, rolling across month and year boundaries. Negative counts are invalid. Without it ForwardDays counts calendar days including today. ForActiveBranches evaluates a caller-supplied activity snapshot for each LIST path. Cold paths get the current period only. Explicit date arrays bypass both options. Avoid I/O inside the predicate.
* There is no global retention fallback. A cutoff can narrow eligibility only. The exclusive period end must be at or before the cutoff. The job stays disabled without policies. Cleanup keeps LIST tenants by default. Enable `PruneEmptyListParts` to remove undeclared LIST branches with no remaining children after RANGE cleanup on tables without guards. Each removed parent counts as one drop. A manual plan is advisory, uses read-only transactions and returns only expired candidates. Early exit stops at the current metadata page (32 candidates). Implement IPartitionCleanupGuard with GuardWith or a singleton registered under the same DI key as the module. Avoid side effects during IsPlan. Errors and denials retain the leaf.
* All three limits default to null. Set positive values only. One run shares its budgets across tables, drops and archives. Equality fits. Oversized or unknown sizes with a byte limit are skipped and smaller candidates can proceed. Duration stops new work. It does not abort an active operation. A concurrent call on the same manager returns a busy report. Other processes have independent run budgets. The executor locks and rechecks the attached leaf, size and guards inside the DDL transaction. A plan grants no authority. The guarded executor always uses transactional detach. Concurrent detach cannot keep the checks and DDL in one transaction, and is incompatible with a default partition. Resolve interrupted external detaches before retrying.
* FreedBytes estimates pre-drop physical sizes including indexes and TOAST. Archiving spends the same budget but frees zero bytes. PostgreSQL may release space later. Reports count commits only. Partial failures propagate with the report on the exception. Local revisions invalidate the affected table. Other processes retain their cache until refresh.
* GetStatisticsAsync reads the physical leaf catalog, including default leaves. Partition parents are excluded. Data includes TOAST. Index bytes and index count refer to direct indexes. Oldest is the first managed range start. Blocked and EligibleBytes evaluate expired leaves with guards and without run limits. This can be as expensive as a dry run. The Sa.Partitional.PostgreSql meter reports module-level inventory on request and run events on execution. Migration batches include idempotent work and cannot be interpreted as physical creations.

## Upgrade and telemetry

Re-ensure legacy partitions to populate the leaf OID before cleanup. Under lock the engine verifies identity, attachment, parent and bounds. A replacement with the same name must be registered before it can be retired. A plan grants no authorization.

The partition.created counter records actual creation, excluding repeated ensures. Coverage measures prepared time ahead. Cleanup lock timings cover the client wait for the candidate lock and elapsed time from acquisition to transaction completion. Preflight coordination and its locks are separate. A lock timeout bounds an individual acquisition, not total elapsed time.

An optional BeforeLockAsync guard step runs in the DDL transaction before the exclusive leaf lock. It can protect supporting rows through commit. The partition.cleanup.lock.evidence histogram measures this step. Wait measures exclusive lock acquisition. Held spans acquisition through CommitAsync and includes identity checks, final guards, DDL and commit. Timings are client observations on committed operations. Additional locks taken during the evidence step may last longer than held.
