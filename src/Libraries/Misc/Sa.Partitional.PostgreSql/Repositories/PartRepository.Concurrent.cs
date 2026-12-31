using Npgsql;
using Sa.Data.PostgreSql;
using Sa.Partitional.PostgreSql.Cleaning;
using Sa.Partitional.PostgreSql.SqlBuilder;
using System.Data;

namespace Sa.Partitional.PostgreSql.Repositories;

internal sealed partial class PartRepository
{
    // Guards require an atomic check and retirement. Never separate their decision from DDL.
    private bool Concurrent(ITableSettings table)
        => limits?.RetirementStrategy == PartitionRetirementStrategy.DetachConcurrently
            && table.Retention is { ArchiveSchema: null } && _guards.Length == 0
            && table.Layout.RequireRange().Guard == null;

    private static string Journal(ITableSettings table)
        => SqlTemplate.QualifiedName(table.DatabaseSchemaName, "__sa_partition_retirements");

    private static async Task<string> ConcurrentSourceAsync(IPgDataSource database, ITableSettings table, CancellationToken ct)
    {
        string journal = Journal(table);
        string exists = $"SELECT to_regclass({SqlTemplate.QuoteLiteral(journal)}) IS NOT NULL";
        if (await database.ExecuteScalarAsync(exists, ct).ConfigureAwait(false) is not true) return table.Registry();
        // Discovery can rebuild the registry without pending or detached leaves. The durable
        // intent takes precedence over a stale row or a new object with the same name.
        return $"""
            (SELECT root,id,leaf_oid,part_values,part_by,from_date,to_date FROM {journal}
             UNION ALL
             SELECT root,id,leaf_oid,part_values,part_by,from_date,to_date FROM {table.Registry()} r
             WHERE NOT EXISTS (SELECT FROM {journal} j WHERE j.root=r.root AND j.id=r.id))
            """;
    }

    // CONCURRENTLY commits internally. A transaction-level advisory lock cannot span it.
    private const string RetirementKey = "hashtextextended('Sa.Partitional.PostgreSql:retirement', 0)";

    private async Task<PartitionCleanupItem> InspectConcurrentAsync(ITableSettings table, PartByRangeInfo part,
        CleanupRun run, CancellationToken ct)
    {
        var result = await RetireRangeAsync(dataSource, table, part, run, limits!.DropDelay, Invalidate, ct).ConfigureAwait(false);
        if (!run.Planning && result.Action == PartitionCleanupAction.Drop)
            LogRetired(result.Action, part.Id, null, result.Bytes!.Value);
        return result;
    }

    internal static async Task<PartitionCleanupItem> RetireRangeAsync(IPgDataSource database, ITableSettings table,
        PartByRangeInfo part, CleanupRun run, TimeSpan delay, Action<string>? invalidate, CancellationToken ct)
    {
        if (table.DefaultPartition)
            return new(table.FullName, part.Id, null, PartitionCleanupAction.Blocked, "default_partition");
        if (run.TimedOut) return new(table.FullName, part.Id, null, PartitionCleanupAction.Skip, "time_limit");
        if (System.Transactions.Transaction.Current != null && !run.Planning)
            throw new InvalidOperationException("Concurrent detach requires a connection outside an ambient transaction.");

        await using var db = await database.OpenDbConnectionAsync(ct).ConfigureAwait(false);
        var operation = new ConcurrentRetirement(db, table, part, run);
        if (run.Planning) return await operation.InspectAsync(ct).ConfigureAwait(false);

        await using var gate = new NpgsqlCommand($"SELECT pg_try_advisory_lock({RetirementKey})", db);
        bool unlock = true;
        try
        {
            unlock = await gate.ExecuteScalarAsync(ct).ConfigureAwait(false) is true;
            if (!unlock)
                return new(table.FullName, part.Id, null, PartitionCleanupAction.Blocked, "retirement_busy");
            var item = await operation.InspectAsync(ct).ConfigureAwait(false);
            if (item.Action != PartitionCleanupAction.Drop) return item;
            try
            {
                await operation.DetachAsync(ct).ConfigureAwait(false);
            }
            finally
            {
                // A cancelled command may already have committed its first phase.
                invalidate?.Invoke(table.FullName);
            }
            var result = await operation.DropAsync(delay, ct).ConfigureAwait(false);
            if (result.Action == PartitionCleanupAction.Drop) invalidate?.Invoke(table.FullName);
            return result;
        }
        finally
        {
            // Release even if cancellation raced the acknowledgement of lock acquisition.
            if (unlock && db.State == ConnectionState.Open)
            {
                gate.CommandText = $"SELECT pg_advisory_unlock({RetirementKey})";
                await gate.ExecuteNonQueryAsync(CancellationToken.None).ConfigureAwait(false);
            }
        }
    }

    private sealed class ConcurrentRetirement(NpgsqlConnection db, ITableSettings table, PartByRangeInfo part, CleanupRun run)
    {
        private readonly string _parent = table.GetQualifiedTableName(part.PartValues.ToArray().AsSpan());
        private readonly string _leaf = SqlTemplate.RequoteStoredQualifiedName(part.Id);
        private readonly string _journal = Journal(table);
        private readonly string _root = SqlTemplate.QuoteLiteral(table.FullName);
        private readonly string _id = SqlTemplate.QuoteLiteral(part.Id);
        private string _phase = "attached";

        private PartitionCleanupItem Blocked(string reason)
            => new(table.FullName, part.Id, null, PartitionCleanupAction.Blocked, reason);

        private PartitionCleanupItem Decision(long bytes)
            => run.Limit(bytes) is { } limit
                ? new(table.FullName, part.Id, bytes, PartitionCleanupAction.Skip, limit)
                : new(table.FullName, part.Id, bytes, PartitionCleanupAction.Drop, _phase == "attached" ? "expired" : _phase);

        internal async Task<PartitionCleanupItem> InspectAsync(CancellationToken ct)
        {
            var period = table.Layout.RequireRange().Period;
            if (part.LeafOid == null || part.PartBy.Name != period.Name || part.FromDate != period.GetRange(part.FromDate).Start
                || part.PartValues.Count != table.Layout.ListColumns.Count
                || part.Id != table.GetQualifiedTableName(part.FromDate, [.. part.PartValues]))
            {
                return Blocked("identity_changed");
            }

            await using var tx = await db.BeginTransactionAsync(ct).ConfigureAwait(false);
            await using var cmd = new NpgsqlCommand(null, db, tx);
            cmd.CommandText = (run.Planning ? "SET TRANSACTION READ ONLY;" : "SET LOCAL lock_timeout='80ms';")
                + " SET LOCAL timezone='UTC'; SET LOCAL datestyle='ISO, YMD'";
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            if (!run.Planning)
            {
                cmd.CommandText = $"LOCK TABLE ONLY {_parent}, ONLY {_leaf} IN SHARE UPDATE EXCLUSIVE MODE";
                await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }
            long? bytes = await VerifyAsync(cmd, table, part, ct).ConfigureAwait(false);
            cmd.Parameters.Clear();
            if (bytes == null) return await ResumeAsync(cmd, ct).ConfigureAwait(false);
            cmd.CommandText = $"""
                SELECT CASE WHEN partdefid<>0 THEN 'default_partition'
                    WHEN EXISTS (SELECT FROM pg_inherits WHERE inhparent=partrelid AND inhdetachpending)
                    THEN 'detach_pending' END
                FROM pg_partitioned_table WHERE partrelid=to_regclass({SqlTemplate.QuoteLiteral(_parent)})
                """;
            if (await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false) is string reason) return Blocked(reason);
            var result = Decision(bytes.Value);
            if (run.Planning || result.Action != PartitionCleanupAction.Drop) return result;
            if (!await RecordIntentAsync(cmd, ct).ConfigureAwait(false)) return Blocked("identity_changed");
            await tx.CommitAsync(ct).ConfigureAwait(false);
            return result;
        }

        private async Task<bool> RecordIntentAsync(NpgsqlCommand cmd, CancellationToken ct)
        {
            // Save the original ownership proof before PostgreSQL clears the partition bound.
            cmd.CommandText = $"""
                CREATE TABLE IF NOT EXISTS {_journal} (
                    root text NOT NULL, id text NOT NULL, leaf_oid oid NOT NULL, parent_oid oid NOT NULL,
                    part_values text NOT NULL, part_by text NOT NULL, from_date bigint NOT NULL, to_date bigint NOT NULL,
                    stamp text NOT NULL, drop_after timestamptz, PRIMARY KEY(root,id));
                INSERT INTO {_journal} AS j (root,id,leaf_oid,parent_oid,stamp,part_values,part_by,from_date,to_date)
                SELECT root,id,leaf_oid,to_regclass({SqlTemplate.QuoteLiteral(_parent)}),
                       obj_description(leaf_oid,'pg_class'),part_values,part_by,from_date,to_date
                FROM {table.Registry()}
                WHERE root={_root} AND id={_id} AND leaf_oid={part.LeafOid}::oid
                ON CONFLICT(root,id) DO UPDATE SET stamp=excluded.stamp
                  WHERE j.leaf_oid=excluded.leaf_oid AND j.parent_oid=excluded.parent_oid
                    AND j.stamp=excluded.stamp AND j.drop_after IS NULL
                """;
            return await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false) == 1;
        }

        private async Task<PartitionCleanupItem> ResumeAsync(NpgsqlCommand cmd, CancellationToken ct)
        {
            cmd.CommandText = $"SELECT to_regclass({SqlTemplate.QuoteLiteral(_journal)}) IS NOT NULL";
            if (await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false) is not true) return Blocked("identity_changed");
            cmd.CommandText = RecoverySql();
            await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            if (!await reader.ReadAsync(ct).ConfigureAwait(false)) return Blocked("identity_changed");
            _phase = reader.GetString(0);
            return Decision(reader.GetInt64(1));
        }

        internal async Task DetachAsync(CancellationToken ct)
        {
            if (_phase == "detached") return;
            string suffix = _phase == "pending" ? "FINALIZE" : "CONCURRENTLY";
            await using var cmd = new NpgsqlCommand($"ALTER TABLE {_parent} DETACH PARTITION {_leaf} {suffix}", db);
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        internal async Task<PartitionCleanupItem> DropAsync(TimeSpan delay, CancellationToken ct)
        {
            // Persist a database-clock deadline. No transaction or relation lock spans the wait.
            await using var cmd = new NpgsqlCommand($"""
                UPDATE {_journal} SET drop_after=coalesce(drop_after,clock_timestamp()+@delay)
                WHERE root={_root} AND id={_id} AND leaf_oid={part.LeafOid}::oid
                RETURNING drop_after-clock_timestamp()
                """, db);
            cmd.Parameters.AddWithValue("delay", delay);
            if (await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false) is not TimeSpan remaining) return Blocked("identity_changed");
            if (remaining > TimeSpan.Zero)
                await Task.Delay(TimeSpan.FromMilliseconds(Math.Ceiling(remaining.TotalMilliseconds)), ct).ConfigureAwait(false);

            await using var tx = await db.BeginTransactionAsync(ct).ConfigureAwait(false);
            cmd.Transaction = tx;
            cmd.Parameters.Clear();
            cmd.CommandText = $"SET LOCAL lock_timeout='80ms'; LOCK TABLE {_leaf} IN ACCESS EXCLUSIVE MODE";
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            var item = await ResumeAsync(cmd, ct).ConfigureAwait(false);
            if (item.Action != PartitionCleanupAction.Drop) return item;
            if (_phase != "detached") return Blocked("identity_changed");
            cmd.CommandText = $"""
                DROP TABLE {_leaf};
                DELETE FROM {table.Registry()} WHERE root={_root} AND id={_id} AND leaf_oid={part.LeafOid}::oid;
                DELETE FROM {_journal} WHERE root={_root} AND id={_id} AND leaf_oid={part.LeafOid}::oid
                """;
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            await tx.CommitAsync(ct).ConfigureAwait(false);
            return item;
        }

        private string RecoverySql()
        {
            string parent = SqlTemplate.QuoteLiteral(_parent);
            string suffix = SqlTemplate.QuoteLiteral(":" + PartitionCatalog.Data(table, [.. part.PartValues], part.FromDate));
            string size = table.Layout.NestedHash
                ? "(SELECT sum(pg_total_relation_size(relid))::bigint FROM pg_partition_tree(c.oid) WHERE isleaf)"
                : "pg_total_relation_size(c.oid)";
            return $"""
                SELECT CASE WHEN i.inhdetachpending THEN 'pending' ELSE 'detached' END, {size}
                FROM {_journal} j JOIN pg_class c ON c.oid=j.leaf_oid
                LEFT JOIN pg_inherits i ON i.inhrelid=c.oid
                WHERE j.root={_root} AND j.id={_id} AND j.leaf_oid={part.LeafOid}::oid
                  AND c.oid=to_regclass({_id}) AND j.parent_oid=to_regclass({parent})
                  AND j.stamp=obj_description(c.oid,'pg_class')
                  AND starts_with(j.stamp,'sa1:'||c.oid::text||':'||j.parent_oid::text||':')
                  AND right(j.stamp,length({suffix}))={suffix}
                  AND ((i.inhparent=j.parent_oid AND i.inhdetachpending AND c.relispartition)
                    OR (i.inhrelid IS NULL AND NOT c.relispartition))
                  AND {PartitionCatalog.Lookup(table, [.. part.PartValues], null)}
                  AND {PartitionCatalog.CheckRetiringTree(table, [.. part.PartValues], part.FromDate)}
                """;
        }
    }
}
