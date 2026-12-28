using Microsoft.Extensions.Logging;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;

namespace Sa.Partitional.PostgreSql.Cleaning;

internal sealed partial class PartCleanupService(
    IPartRepository repository,
    PartitionCleanupSettings settings,
    ISqlBuilder sqlBuilder,
    ILogger<PartCleanupService> logger,
    TimeProvider? timeProvider = null) : IPartitionCleanupService
{
    private readonly TimeProvider _clock = timeProvider ?? TimeProvider.System;
    private int _running;
    private IMaintenanceStore Store => repository as IMaintenanceStore ?? throw new NotSupportedException();

    public Task<PartitionCleanupResult> CleanAsync(string tableName, CancellationToken cancellationToken)
        => CleanCoreAsync([sqlBuilder.ResolveTable(tableName)], null, cancellationToken);

    public Task<PartitionCleanupResult> CleanAsync(DateTimeOffset toDate, CancellationToken cancellationToken)
        => CleanCoreAsync(sqlBuilder.Tables, toDate, cancellationToken);

    public Task<PartitionCleanupResult> CleanAsync(CancellationToken cancellationToken)
        => CleanCoreAsync(sqlBuilder.Tables, null, cancellationToken);

    private async Task<PartitionCleanupResult> CleanCoreAsync(IReadOnlyCollection<ISqlTableBuilder> tables, DateTimeOffset? cutoff, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        settings.ValidateModes();
        var run = new CleanupRun(settings, false);
        if (Interlocked.Exchange(ref _running, 1) != 0) return run.Report with { Skipped = 1, LimitReached = true };
        try
        {
            Exception? firstError = null;
            foreach (var table in tables)
            {
                ct.ThrowIfCancellationRequested();
                if (run.Finished) break;
                if (table.PartBy == null || table.Retention == null) continue;
                try
                {
                    var error = await CleanTableAsync(table, cutoff, run, ct).ConfigureAwait(false);
                    firstError ??= error;
                    if (error == null && settings.PruneEmptyListParts && table.Settings.Layout.ListColumns.Count > 0 && !run.Finished)
                        await Store.PruneBranchesAsync(table.FullName, run, ct).ConfigureAwait(false);
                }
                catch (Exception ex) when (!ct.IsCancellationRequested)
                {
                    LogTableCleanupFailed(ex, table.FullName);
                    run.Failed++;
                    firstError ??= ex;
                }
            }
            ct.ThrowIfCancellationRequested();
            if (firstError != null) ExceptionDispatchInfo.Capture(firstError).Throw();
            PartitionCleanupResult result = run.Report;
            PartitionTelemetry.Record(settings.Module, result, true, _clock.GetUtcNow());
            return result;
        }
        catch (Exception ex)
        {
            PartitionCleanupResult partial = run.Report;
            PartitionTelemetry.Record(settings.Module, partial, false, _clock.GetUtcNow());
            ex.Data[nameof(PartitionCleanupResult)] = partial;
            throw;
        }
        finally
        {
            Volatile.Write(ref _running, 0);
        }
    }

    private DateTimeOffset Cutoff(PartitionRetention policy, DateTimeOffset? requested)
    {
        var now = _clock.GetUtcNow();
        if (policy.After > now - DateTimeOffset.MinValue) return DateTimeOffset.MinValue;
        var end = now.Subtract(policy.After);
        return requested < end ? requested.Value : end;
    }

    private async Task<Exception?> CleanTableAsync(ISqlTableBuilder table, DateTimeOffset? cutoff, CleanupRun run, CancellationToken ct)
    {
        var until = Cutoff(table.Retention ?? throw new InvalidOperationException("Missing retention policy."), cutoff);
        if (repository is not IMaintenanceStore store)
        {
            // A legacy adapter cannot guarantee byte limits or transaction-bound checks.
            throw new NotSupportedException("Cleanup requires a transaction-aware repository.");
        }
        Exception? first = null;
        await foreach (var part in store.Candidates(table.Settings, until, ct).ConfigureAwait(false))
        {
            if (run.Finished) break;
            try
            {
                var item = await store.InspectAsync(table.Settings, part, run, ct).ConfigureAwait(false);
                run.Record(item);
                if (run.Finished) break;
                if (item.Action == PartitionCleanupAction.Blocked)
                    LogBlocked(part.Id, item.Reason, (_clock.GetUtcNow() - part.FromDate).TotalDays);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                LogTableCleanupFailed(ex, table.FullName);
                run.Failed++;
                first ??= ex;
            }
        }
        return first;
    }

    public IAsyncEnumerable<PartitionCleanupItem> PlanCleanupAsync(CancellationToken cancellationToken)
        => PlanAsync(sqlBuilder.Tables, false, cancellationToken);

    public IAsyncEnumerable<PartitionCleanupItem> PlanCleanupAsync(string tableName, CancellationToken cancellationToken)
        => PlanAsync([sqlBuilder.ResolveTable(tableName)], false, cancellationToken);

    private async IAsyncEnumerable<PartitionCleanupItem> PlanAsync(IReadOnlyCollection<ISqlTableBuilder> tables,
        bool statistics, [EnumeratorCancellation] CancellationToken ct)
    {
        settings.ValidateModes();
        ct.ThrowIfCancellationRequested();
        var run = new CleanupRun(statistics ? new() { ArchiveCollisionMode = settings.ArchiveCollisionMode } : settings, true);
        foreach (var table in tables)
        {
            if (table.PartBy == null || table.Retention == null) continue;
            var until = Cutoff(table.Retention, null);
            await foreach (var part in Store.Candidates(table.Settings, until, ct).ConfigureAwait(false))
            {
                if (run.TimedOut) yield break;
                var item = await Store.InspectAsync(table.Settings, part, run, ct).ConfigureAwait(false);
                run.Record(item);
                yield return item;
            }
        }
    }

    public Task<PartitionStatistics> GetStatisticsAsync(CancellationToken cancellationToken)
        => StatisticsAsync(sqlBuilder.Tables, cancellationToken);

    public Task<PartitionStatistics> GetStatisticsAsync(string tableName, CancellationToken cancellationToken)
        => StatisticsAsync([sqlBuilder.ResolveTable(tableName)], cancellationToken);

    private static TimeSpan? Shorter(TimeSpan? current, TimeSpan? next)
        => current == null || next < current ? next : current;

    private async Task<PartitionStatistics> StatisticsAsync(IReadOnlyCollection<ISqlTableBuilder> tables, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        long count = 0, data = 0, indexes = 0, indexCount = 0, max = 0, largestIndex = 0;
        DateTimeOffset? oldest = null;
        TimeSpan? coverage = null;
        foreach (var table in tables)
        {
            var size = await Store.MeasureAsync(table.Settings, ct).ConfigureAwait(false);
            coverage = Shorter(coverage, size.Coverage);
            count += size.PartitionCount;
            data += size.DataBytes;
            indexes += size.IndexBytes;
            indexCount += size.IndexCount;
            max = Math.Max(max, size.LargestPartitionBytes);
            largestIndex = Math.Max(largestIndex, size.LargestIndexBytes);
            var first = await Store.Candidates(table.Settings, DateTimeOffset.MaxValue, ct).FirstOrDefaultAsync(ct).ConfigureAwait(false);
            if (first != null && (oldest == null || first.FromDate < oldest)) oldest = first.FromDate;
        }
        int blocked = 0;
        long eligible = 0;
        await foreach (var item in PlanAsync(tables, true, ct).ConfigureAwait(false))
        {
            if (item.Action == PartitionCleanupAction.Blocked) blocked++;
            if (item.Action is PartitionCleanupAction.Archive or PartitionCleanupAction.Drop) eligible += item.Bytes ?? 0;
        }
        PartitionStatistics result = new(count, data, indexes, indexCount, max, largestIndex, blocked, oldest) { EligibleBytes = eligible, Coverage = coverage };
        if (ReferenceEquals(tables, sqlBuilder.Tables)) PartitionTelemetry.Inventory(settings.Module, result, _clock.GetUtcNow());
        return result;
    }

    [LoggerMessage(EventId = 207, Level = LogLevel.Error, Message = "Cleanup of {TableName} failed. Other candidates will still be processed.")]
    partial void LogTableCleanupFailed(Exception exception, string tableName);

    [LoggerMessage(EventId = 258, Level = LogLevel.Warning, Message = "Blocked {Leaf} at age {Days} days ({Reason})")]
    partial void LogBlocked(string leaf, string reason, double days);
}
