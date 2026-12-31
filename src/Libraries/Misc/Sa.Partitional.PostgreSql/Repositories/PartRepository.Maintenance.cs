using Microsoft.Extensions.Logging;
using Npgsql;
using Sa.Data.PostgreSql;
using Sa.Partitional.PostgreSql.Cleaning;
using Sa.Partitional.PostgreSql.SqlBuilder;
using System.Diagnostics;
using System.Runtime.CompilerServices;

namespace Sa.Partitional.PostgreSql.Repositories;

internal sealed partial class PartRepository : IMaintenanceStore
{
    private readonly IPartitionCleanupGuard[] _guards = guards?.ToArray() ?? [];

    public IAsyncEnumerable<PartByRangeInfo> Candidates(ITableSettings table, DateTimeOffset until, CancellationToken ct)
        => ReadCandidatesAsync(dataSource, table, until, Concurrent(table), ct);

    internal static async IAsyncEnumerable<PartByRangeInfo> ReadCandidatesAsync(IPgDataSource database,
        ITableSettings table, DateTimeOffset until, bool concurrent, [EnumeratorCancellation] CancellationToken ct)
    {
        if (table.Layout.Range == null) yield break;
        long from = long.MinValue;
        string after = "";
        // The live view intentionally excludes pending and detached leaves. The concurrent
        // path also needs their registry rows, but never trusts a row as proof of ownership.
        string source = concurrent ? await ConcurrentSourceAsync(database, table, ct).ConfigureAwait(false) : table.Leaves();
        string sql = $"""
            SELECT id,root,part_values,part_by,from_date,leaf_oid FROM {source} m
            WHERE root=@root AND from_date<@until AND to_date<=@until AND (from_date,id)>(@from,@after)
            ORDER BY from_date,id LIMIT 32
            """;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            List<PartByRangeInfo> page;
            try
            {
                page = await database.ExecuteReaderListAsync(sql, ReadPartInfo,
                    [new NpgsqlParameter<string>("root", table.FullName), new NpgsqlParameter<long>("until", until.ToUnixTimeSeconds()),
                     new NpgsqlParameter<long>("from", from), new NpgsqlParameter<string>("after", after)], ct).ConfigureAwait(false);
            }
            catch (PostgresException ex) when (UndefinedTable(ex))
            {
                yield break;
            }
            foreach (var part in page)
            {
                ct.ThrowIfCancellationRequested();
                if (table.Layout.RequireRange().Period.GetRange(part.FromDate).End <= until) yield return part;
            }
            if (page.Count < 32) yield break;
            from = page[^1].FromDate.ToUnixTimeSeconds();
            after = page[^1].Id;
        }
    }

    public async Task<PartitionCleanupItem> InspectAsync(ITableSettings table, PartByRangeInfo part, CleanupRun run, CancellationToken ct)
    {
        try
        {
            if (Concurrent(table)) return await InspectConcurrentAsync(table, part, run, ct).ConfigureAwait(false);
            if (await PrepareAsync(table, part, run, ct).ConfigureAwait(false) is { } stop) return stop;
            if (run.TimedOut) return new(table.FullName, part.Id, null, PartitionCleanupAction.Skip, "time_limit");
            var item = await InspectCoreAsync(table, part, run, ct).ConfigureAwait(false);
            if (!run.Planning && item.Action is PartitionCleanupAction.Drop or PartitionCleanupAction.Archive
                && table.Layout.RequireRange().Guard is IPartitionCleanupPreparation preparation)
            {
                await ReleaseAsync(preparation, part, ct).ConfigureAwait(false);
            }
            return item;
        }
        catch (PostgresException ex) when (ex.SqlState is "55P03" or "40P01" or "42P01")
        {
            return new(table.FullName, part.Id, null, PartitionCleanupAction.Blocked, ex.SqlState);
        }
    }

    private async Task ReleaseAsync(IPartitionCleanupPreparation preparation, PartByRangeInfo part, CancellationToken ct)
    {
        // The DDL is committed. A failed housekeeping step must not erase the committed result.
        try
        {
            await using var tx = await dataSource.BeginTransactionAsync(ct).ConfigureAwait(false);
            await preparation.ReleaseAsync(part.LeafOid ?? throw new InvalidOperationException("Missing partition OID."), tx, ct).ConfigureAwait(false);
            await tx.CommitAsync(ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            LogGuardFailure(part.Id, ex);
        }
    }

    private async Task<PartitionCleanupItem> InspectCoreAsync(ITableSettings table, PartByRangeInfo part, CleanupRun run, CancellationToken ct)
    {
        string leaf = SqlTemplate.RequoteStoredQualifiedName(part.Id);
        await using var tx = await dataSource.BeginTransactionAsync(ct).ConfigureAwait(false);
        await using var cmd = new NpgsqlCommand(null, tx.Connection, tx.Transaction);
        long evidence = Stopwatch.GetTimestamp();
        cmd.CommandText = (run.Planning ? "SET TRANSACTION READ ONLY;" : "SET LOCAL lock_timeout='80ms';")
            + " SET LOCAL timezone='UTC'; SET LOCAL datestyle='ISO, YMD'";
        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        ArchivePlan? archive = null;
        string? schema = table.Retention?.ArchiveSchema;
        if (schema != null)
        {
            EnsureArchiveSchemaIsSeparate(table, schema);
            archive = new(table, part, schema, run.Collision);
            if (!await archive.PrepareAsync(cmd, run.Planning, ct).ConfigureAwait(false))
                return new(table.FullName, part.Id, null, PartitionCleanupAction.Blocked, "archive_collision");
            cmd.Parameters.Clear();
        }
        if (!run.Planning && table.Layout.RequireRange().Guard is IPartitionCleanupPreparation preparation)
        {
            var protectedRows = await preparation.BeforeLockAsync(new(tx, leaf, part, false), ct).ConfigureAwait(false);
            if (!protectedRows.Allowed) return new(table.FullName, part.Id, null, PartitionCleanupAction.Blocked, protectedRows.Reason);
        }
        long started = Stopwatch.GetTimestamp();
        if (!run.Planning)
        {
            cmd.CommandText = $"""
                LOCK TABLE ONLY {table.GetQualifiedTableName(part.PartValues.ToArray().AsSpan())} IN ACCESS EXCLUSIVE MODE;
                LOCK TABLE {leaf} IN ACCESS EXCLUSIVE MODE
                """;
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        long acquired = Stopwatch.GetTimestamp();
        long? bytes = await VerifyAsync(cmd, table, part, ct).ConfigureAwait(false);
        PartitionCleanupItem Item(PartitionCleanupAction action, string reason) => new(table.FullName, part.Id, bytes, action, reason);
        if (bytes == null) return Item(PartitionCleanupAction.Blocked, "identity_changed");
        if (run.Limit(bytes) is { } limit) return Item(PartitionCleanupAction.Skip, limit);
        long verified = Stopwatch.GetTimestamp();
        var decision = await EvaluateAsync(table, new(tx, leaf, part, run.Planning), ct).ConfigureAwait(false);
        if (!decision.Allowed) return Item(PartitionCleanupAction.Blocked, decision.Reason);
        long guarded = Stopwatch.GetTimestamp();
        var item = Item(archive == null ? PartitionCleanupAction.Drop : PartitionCleanupAction.Archive, decision.Reason);
        if (run.Planning) return item;
        if (!await ExecuteRetirementAsync(tx, cmd, table, part, archive, ct).ConfigureAwait(false))
            return Item(PartitionCleanupAction.Blocked, "archive_collision");
        long executed = Stopwatch.GetTimestamp();
        await tx.CommitAsync(ct).ConfigureAwait(false);
        PartitionTelemetry.RecordLock(limits?.Module ?? "", evidence, started, acquired, verified, guarded, executed);
        Invalidate(table.FullName);
        LogRetired(item.Action, leaf, schema, bytes.Value);
        return item;
    }

    private static async Task<bool> ExecuteRetirementAsync(PgTransaction tx, NpgsqlCommand cmd, ITableSettings table,
        PartByRangeInfo part, ArchivePlan? archive, CancellationToken ct)
    {
        if (archive != null && !await archive.MatchesAsync(cmd, ct).ConfigureAwait(false))
            return false;
        string sql = archive?.MoveSql() ?? table.DropPartSql(part.Id);
        sql += $"\nDELETE FROM {table.Registry()} WHERE root={SqlTemplate.QuoteLiteral(table.FullName)} AND id={SqlTemplate.QuoteLiteral(part.Id)} AND leaf_oid={part.LeafOid}::oid;";
        try
        {
            await ExecuteInTransactionAsync(tx, sql, ct).ConfigureAwait(false);
        }
        catch (PostgresException ex) when (archive != null && ex.SqlState is PostgresErrorCodes.DuplicateTable or PostgresErrorCodes.DuplicateObject)
        {
            // Another session can claim a free name after the last catalog read. Roll back the detach.
            return false;
        }
        return true;
    }

    private async ValueTask<PartitionCleanupDecision> EvaluateAsync(ITableSettings table, PartitionCleanupContext context, CancellationToken ct)
    {
        try
        {
            foreach (var guard in _guards)
            {
                var decision = await guard.EvaluateAsync(context, ct).ConfigureAwait(false);
                if (!decision.Allowed) return decision;
            }
            return table.Layout.RequireRange().Guard is { } local
                ? await local.EvaluateAsync(context, ct).ConfigureAwait(false)
                : new(true, "expired");
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            LogGuardFailure(context.QualifiedLeaf, ex);
            return new(false, "guard_error");
        }
    }

    public async Task<PartitionStatistics> MeasureAsync(ITableSettings table, CancellationToken ct)
    {
        string sql = """
            WITH leaves AS (SELECT relid FROM pg_partition_tree(to_regclass(@root)) WHERE isleaf),
            sizes AS (SELECT pg_table_size(relid) AS data,pg_indexes_size(relid) AS indexes FROM leaves),
            indexes AS (SELECT pg_relation_size(i.indexrelid) AS bytes FROM leaves l JOIN pg_index i ON i.indrelid=l.relid)
            SELECT count(*),coalesce(sum(data),0)::bigint,coalesce(sum(indexes),0)::bigint,
                (SELECT count(*) FROM indexes),coalesce(max(data+indexes),0),(SELECT coalesce(max(bytes),0) FROM indexes) FROM sizes
            """;
        string root = SqlTemplate.QualifiedName(table.DatabaseSchemaName, table.DatabaseTableName);
        var rows = await dataSource.ExecuteReaderListAsync(sql, static r => new PartitionStatistics(
            r.GetInt64(0), r.GetInt64(1), r.GetInt64(2), r.GetInt64(3), r.GetInt64(4), r.GetInt64(5), 0, null),
            [new NpgsqlParameter<string>("root", root)], ct).ConfigureAwait(false);
        if (table.Layout.Range == null || rows[0].PartitionCount == 0) return rows[0];
        return rows[0] with { Coverage = await CoverageAsync(table, ct).ConfigureAwait(false) };
    }

    private async Task<TimeSpan?> CoverageAsync(ITableSettings table, CancellationToken ct)
    {
        long now = (clock ?? TimeProvider.System).GetUtcNow().ToUnixTimeSeconds();
        string sql = $"""
            WITH managed AS (SELECT * FROM {table.Leaves()} leaves), branches AS (
                SELECT DISTINCT part_values FROM managed WHERE root=@root
            ), periods AS (
                SELECT part_values, from_date, to_date,
                    lag(to_date,1,@now) OVER (PARTITION BY part_values ORDER BY from_date) AS previous
                FROM managed m
                JOIN pg_inherits i ON i.inhrelid=m.leaf_oid AND NOT i.inhdetachpending
                WHERE m.root=@root AND to_date>@now AND m.leaf_oid=to_regclass(m.id)
            ), windows AS (
                SELECT part_values,coalesce(min(previous) FILTER(WHERE previous<from_date),max(to_date)) AS until
                FROM periods GROUP BY part_values
            )
            SELECT min(coalesce(until,@now)-@now) FROM branches LEFT JOIN windows USING(part_values)
            """;
        try
        {
            var seconds = await dataSource.ExecuteReaderListAsync(sql, static r => r.IsDBNull(0) ? (long?)null : r.GetInt64(0),
                [new NpgsqlParameter<string>("root", table.FullName), new NpgsqlParameter<long>("now", now)], ct).ConfigureAwait(false);
            return seconds[0] is { } span ? TimeSpan.FromSeconds(span) : null;
        }
        catch (PostgresException ex) when (UndefinedTable(ex))
        {
            return null;
        }
    }

    [LoggerMessage(EventId = 256, Level = LogLevel.Information, Message = "Committed {Action} of {Leaf}, archive {Schema}, physical bytes {Bytes}")]
    private partial void LogRetired(PartitionCleanupAction action, string leaf, string? schema, long bytes);

    [LoggerMessage(EventId = 257, Level = LogLevel.Warning, Message = "Retirement guard failed for {Leaf}")]
    private partial void LogGuardFailure(string leaf, Exception error);
}
