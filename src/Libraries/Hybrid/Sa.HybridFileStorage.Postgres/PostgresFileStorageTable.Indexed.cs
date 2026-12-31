using Microsoft.Extensions.Logging;
using Npgsql;
using Sa.Partitional.PostgreSql;

namespace Sa.HybridFileStorage.Postgres;

internal sealed partial class PostgresFileStorageTable
{
    private readonly IndexedLayout? _indexed = options.Indexed ? new(options) : null;
    private IndexedLayout Layout => _indexed ?? throw new InvalidOperationException();
    private sealed record Periods(DateOnly? Data, DateOnly? Meta);
    private volatile Periods? _last;

    private async Task EnsureIndexedAsync(FilePlacement placement, DateTimeOffset now, CancellationToken ct)
    {
        bool Ready() => _last is { } cached && cached.Data == placement.Data && cached.Meta == placement.Meta
            && Current(placement, now);
        if (Ready()) return;
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (Ready()) return;
            await using var tx = await database.BeginTransactionAsync(ct).ConfigureAwait(false);
            await using var cmd = new NpgsqlCommand("SELECT pg_advisory_xact_lock(hashtextextended(@schema,0))", tx.Connection, tx.Transaction);
            cmd.Parameters.AddWithValue("schema", _schema);
            cmd.Parameters.AddWithValue("root", _name);
            cmd.Parameters.AddWithValue("basket", options.Basket);
            cmd.Parameters.AddWithValue("layout", _layout);
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            if (!_verified) await CreateIndexedAsync(cmd, ct).ConfigureAwait(false);
            cmd.CommandText = Layout.EnsureSql(placement.Data, placement.Meta);
            if (cmd.CommandText.Length != 0) await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            await tx.CommitAsync(ct).ConfigureAwait(false);
            _verified = true;
            if (Current(placement, now)) _last = new(placement.Data, placement.Meta);
        }
        finally
        {
            _gate.Release();
        }
    }

    private bool Current(FilePlacement placement, DateTimeOffset now)
        => Active(placement.Data, options.DataPartition, now) && Active(placement.Meta, options.MetadataPartition, now);

    private static bool Active(DateOnly? period, FilePartitionPeriod unit, DateTimeOffset now)
        => period == null || period >= (unit == FilePartitionPeriod.Month ? Month(now) : DateOnly.FromDateTime(now.UtcDateTime));

    private async Task CreateIndexedAsync(NpgsqlCommand cmd, CancellationToken ct)
    {
        cmd.CommandText = $"""
            CREATE SCHEMA IF NOT EXISTS {_schema};
            CREATE TABLE IF NOT EXISTS {_schema}.__sa_file_tenants (
                root text NOT NULL, tenant int NOT NULL, basket text NOT NULL, leaf oid,
                status text NOT NULL, PRIMARY KEY(root,tenant));
            SELECT basket=@basket AND status=@layout AND leaf=to_regclass(@root)
            FROM {_schema}.__sa_file_tenants WHERE root=@root AND tenant=-1
            """;
        var owned = await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false);
        if (owned is true) return;
        if (owned != null) throw new InvalidOperationException("Incompatible indexed basket or partition layout.");
        cmd.CommandText = Layout.CreateSql() + $"""

            INSERT INTO {_schema}.__sa_file_tenants VALUES (@root,-1,@basket,@root::regclass,@layout);
            """;
        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    internal async Task<int> SweepIndexedAsync(DateTimeOffset now, ILogger? logger, CancellationToken ct)
    {
        int data = await RetireAsync(Layout.Data, "_data", now, logger, ct).ConfigureAwait(false);
        int meta = await RetireAsync(Layout.Meta, "_meta", now, logger, ct).ConfigureAwait(false);
        string index = IndexedLayout.Name(options, "_index");
        // Avoid rescanning today's still-live keys in every batch. Reads enforce the exact deadline.
        int removed = await DeleteBatchAsync($"""
            WITH expired AS (
                SELECT tenant_id,path,version FROM {index}
                WHERE cleanup_day < (@now AT TIME ZONE 'UTC')::date AND metadata_expires_at <= @now
                ORDER BY cleanup_day LIMIT @batch FOR UPDATE SKIP LOCKED
            ) DELETE FROM {index} i USING expired e
              WHERE i.tenant_id=e.tenant_id AND i.path=e.path AND i.version=e.version AND i.metadata_expires_at<=@now
            """, now, ct).ConfigureAwait(false);
        return Math.Max(removed, Math.Max(data, meta));
    }

    private Task<int> DeleteBatchAsync(string sql, DateTimeOffset now, CancellationToken ct)
        => database.ExecuteNonQueryAsync(sql,
            [new NpgsqlParameter<DateTimeOffset>("now", now), new NpgsqlParameter<int>("batch", options.CleanupBatchSize)], ct);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Deferred cleanup of {Count} partition(s) on {Table}")]
    private static partial void LogBlockedRanges(ILogger logger, int count, string table);

    private async Task<int> RetireAsync(PartitionDdl? ddl, string suffix, DateTimeOffset now, ILogger? logger, CancellationToken ct)
    {
        if (ddl == null)
        {
            string table = IndexedLayout.Name(options, suffix);
            return await DeleteBatchAsync($"""
                WITH expired AS (
                    SELECT file_key FROM {table} WHERE expires_at<=@now
                    ORDER BY expires_at LIMIT @batch FOR UPDATE SKIP LOCKED
                ) DELETE FROM {table} t USING expired e WHERE t.file_key=e.file_key AND t.expires_at<=@now
                """, now, ct).ConfigureAwait(false);
        }
        const int rangeLimit = 16;
        if (options.RetirementStrategy == PartitionRetirementStrategy.DetachConcurrently)
        {
            var result = await ddl.DetachCompletedRangesAsync(database, now, rangeLimit, options.DropDelay, ct).ConfigureAwait(false);
            if (result.Blocked > 0 && logger != null)
                LogBlockedRanges(logger, result.Blocked, IndexedLayout.Name(options, suffix));
            return result.LimitReached ? options.CleanupBatchSize : 0;
        }
        var dates = await database.ExecuteReaderListAsync(ddl.CompletedRangesSql(),
            static row => DateTimeOffset.FromUnixTimeSeconds(row.GetInt64(0)),
            [new NpgsqlParameter<long>("cutoff", now.ToUnixTimeSeconds()), new NpgsqlParameter<int>("limit", rangeLimit)], ct).ConfigureAwait(false);
        foreach (var date in dates)
        {
            await using var tx = await database.BeginTransactionAsync(ct).ConfigureAwait(false);
            await using var cmd = new NpgsqlCommand("SET LOCAL lock_timeout='500ms'; " + ddl.DropRangeSql(date, now), tx.Connection, tx.Transaction);
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            await tx.CommitAsync(ct).ConfigureAwait(false);
        }
        return dates.Count == rangeLimit ? options.CleanupBatchSize : 0;
    }
}
