using Npgsql;
using Sa.Partitional.PostgreSql.Cleaning;
using Sa.Partitional.PostgreSql.SqlBuilder;
using System.Runtime.ExceptionServices;

namespace Sa.Partitional.PostgreSql.Repositories;

internal sealed partial class PartRepository
{
    private async Task<int> RetireAsync(ITableSettings table, DateTimeOffset cutoff, ArchiveCollisionMode mode, CancellationToken ct)
    {
        var settings = limits ?? new();
        settings.ValidateModes();
        var run = new CleanupRun(settings, false) { Collision = mode };
        Exception? first = null;
        await foreach (var part in Candidates(table, RetirementLimit(table, cutoff), ct).ConfigureAwait(false))
        {
            if (run.Finished) break;
            try
            {
                var item = await InspectAsync(table, part, run, ct).ConfigureAwait(false);
                run.Record(item);
                if (run.Finished) break;
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                run.Failed++;
                first ??= ex;
            }
        }
        ct.ThrowIfCancellationRequested();
        if (first != null)
        {
            first.Data[nameof(PartitionCleanupResult)] = run.Report;
            ExceptionDispatchInfo.Capture(first).Throw();
        }
        return run.Report.Dropped + run.Report.Archived;
    }

    private static async Task<long?> VerifyAsync(NpgsqlCommand cmd, ITableSettings table, PartByRangeInfo part, CancellationToken ct)
    {
        var layout = table.Layout.RequireRange();
        var range = layout.Period.GetRange(part.FromDate);
        if (part.LeafOid == null || part.PartBy.Name != layout.Period.Name || part.FromDate != range.Start) return null;
        if (part.Id != table.GetQualifiedTableName(part.FromDate, [.. part.PartValues])) return null;
        string start = table.RangeBoundSql(range.Start);
        string end = table.RangeBoundSql(range.End);
        var bounds = new List<string> { $"FOR VALUES FROM ({start}) TO ({end})" };
        if (layout.KeyType == RangeKeyType.UnixSeconds) bounds.Add($"FOR VALUES FROM ('{start}') TO ('{end}')");
        string size = table.Layout.NestedHash
            ? "(SELECT sum(pg_total_relation_size(relid))::bigint FROM pg_partition_tree(c.oid) WHERE isleaf)"
            : "pg_total_relation_size(c.oid)";
        cmd.CommandText = $"""
            SELECT {size}
            FROM pg_inherits i JOIN pg_class c ON c.oid=i.inhrelid
            WHERE c.oid=@oid AND c.oid=to_regclass(@leaf) AND i.inhparent=to_regclass(@parent)
              AND NOT i.inhdetachpending AND c.relispartition AND c.relkind='{(table.Layout.NestedHash ? 'p' : 'r')}'
              AND pg_get_expr(c.relpartbound,c.oid)=ANY(@bounds)
              AND {PartitionCatalog.Lookup(table, [.. part.PartValues], part.FromDate)}
            """;
        cmd.Parameters.AddWithValue("leaf", part.Id);
        cmd.Parameters.AddWithValue("oid", NpgsqlTypes.NpgsqlDbType.Oid, part.LeafOid.Value);
        cmd.Parameters.AddWithValue("parent", table.GetQualifiedTableName(part.PartValues.ToArray().AsSpan()));
        cmd.Parameters.AddWithValue("bounds", bounds.ToArray());
        return await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false) as long?;
    }

    private async Task<PartitionCleanupItem?> PrepareAsync(ITableSettings table, PartByRangeInfo part, CleanupRun run, CancellationToken ct)
    {
        if (run.Planning || table.Layout.RequireRange().Guard is not IPartitionCleanupPreparation preflight) return null;
        await preflight.EnsureDependenciesAsync(ct).ConfigureAwait(false);
        var stop = await PrepareStepAsync(table, part, run, preflight.ArmAsync, ct).ConfigureAwait(false);
        if (stop != null || run.Finished) return stop ?? new(table.FullName, part.Id, null, PartitionCleanupAction.Skip, "time_limit");
        return await PrepareStepAsync(table, part, run, preflight.PrepareAsync, ct).ConfigureAwait(false);
    }

    private async Task<PartitionCleanupItem?> PrepareStepAsync(ITableSettings table, PartByRangeInfo part, CleanupRun run,
        Func<PartitionCleanupContext, CancellationToken, ValueTask<PartitionCleanupDecision>> step, CancellationToken ct)
    {
        await using var tx = await dataSource.BeginTransactionAsync(ct).ConfigureAwait(false);
        await using var cmd = new NpgsqlCommand("SET LOCAL lock_timeout='80ms'; SET LOCAL timezone='UTC'; SET LOCAL datestyle='ISO, YMD'", tx.Connection, tx.Transaction);
        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        var bytes = await VerifyAsync(cmd, table, part, ct).ConfigureAwait(false);
        if (bytes == null) return new(table.FullName, part.Id, null, PartitionCleanupAction.Blocked, "identity_changed");
        if (run.Limit(bytes) is { } limit) return new(table.FullName, part.Id, bytes, PartitionCleanupAction.Skip, limit);
        var context = new PartitionCleanupContext(tx, SqlTemplate.RequoteStoredQualifiedName(part.Id), part, false);
        try
        {
            var decision = await step(context, ct).ConfigureAwait(false);
            if (!decision.Allowed) return new(table.FullName, part.Id, bytes, PartitionCleanupAction.Blocked, decision.Reason);
            await tx.CommitAsync(ct).ConfigureAwait(false);
            return null;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            LogGuardFailure(part.Id, ex);
            return new(table.FullName, part.Id, bytes, PartitionCleanupAction.Blocked, "preparation_error");
        }
    }
}
