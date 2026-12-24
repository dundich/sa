using Npgsql;
using Sa.Partitional.PostgreSql;
using System.Globalization;

namespace Sa.HybridFileStorage.Postgres;

internal sealed partial class PostgresFileStorageTable
{
    internal async Task PruneAsync(DateTimeOffset now, CancellationToken ct)
    {
        // Find candidates without taking DDL locks. Recheck under lock before detaching.
        var candidates = await database.ExecuteReaderListAsync($"""
            SELECT @root::regclass::oid,p.tenant,p.period,p.leaf
            FROM {_schema}.__sa_file_periods p JOIN {_schema}.__sa_file_tenants t USING(root,tenant)
            WHERE p.root=@root AND t.status='active' AND p.period<@month
              AND NOT EXISTS (SELECT FROM {_name} f WHERE f.tenant_id=p.tenant AND f.data_period=p.period)
            ORDER BY p.period,p.tenant LIMIT 16
            """, static row => (Root: row.GetFieldValue<uint>(0), Tenant: row.GetInt32(1),
                Period: row.GetFieldValue<DateOnly>(2), Leaf: row.GetFieldValue<uint>(3)),
            [new NpgsqlParameter<string>("root", _name), new NpgsqlParameter<DateOnly>("month", Month(now))], ct).ConfigureAwait(false);
        foreach (var item in candidates)
            await DropEmptyMonthAsync(item.Root, item.Tenant, item.Period, item.Leaf, ct).ConfigureAwait(false);
    }

    private async Task DropEmptyMonthAsync(uint root, int tenant, DateOnly month, uint oid, CancellationToken ct)
    {
        string part = FormattableString.Invariant($"{_schema}.sa_{root}_t{tenant}");
        string branch = part + "_data";
        string leaf = branch + "_m" + month.ToString("yyyyMM", CultureInfo.InvariantCulture);
        await using var tx = await database.BeginTransactionAsync(ct).ConfigureAwait(false);
        var partition = new PartByRangeInfo
        {
            RootTableName = _name,
            Id = leaf,
            PartBy = PgPartBy.Month,
            FromDate = new DateTimeOffset(month.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc)),
            PartValues = new StrOrNum[] { tenant }
        };
        IPartitionCleanupGuard guard = new EmptyMonthGuard(_schema, part, branch, oid, tenant, month);
        if (!(await guard.EvaluateAsync(new(tx, leaf, partition, false), ct).ConfigureAwait(false)).Allowed) return;
        await using var cmd = new NpgsqlCommand(null, tx.Connection, tx.Transaction);
        cmd.Parameters.AddWithValue("root", _name);
        cmd.Parameters.AddWithValue("tenant", tenant);
        cmd.Parameters.AddWithValue("period", month);
        cmd.CommandText = $"""
            ALTER TABLE {branch} DETACH PARTITION {leaf};
            DROP TABLE {leaf};
            DELETE FROM {_schema}.__sa_file_periods WHERE root=@root AND tenant=@tenant AND period=@period
            """;
        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        await tx.CommitAsync(ct).ConfigureAwait(false);
    }

    private sealed class EmptyMonthGuard(string schema, string part, string branch, uint oid, int tenant, DateOnly month)
        : IPartitionCleanupGuard
    {
        public async ValueTask<PartitionCleanupDecision> EvaluateAsync(PartitionCleanupContext context, CancellationToken cancellationToken)
        {
            var (tx, leaf, partition, planning) = context;
            await using var cmd = new NpgsqlCommand(null, tx.Connection, tx.Transaction);
            cmd.Parameters.AddWithValue("schema", schema);
            cmd.Parameters.AddWithValue("root", partition.RootTableName);
            cmd.Parameters.AddWithValue("tenant", tenant);
            cmd.Parameters.AddWithValue("period", month);
            cmd.Parameters.AddWithValue("leaf", leaf);
            cmd.Parameters.AddWithValue("branch", branch);
            cmd.Parameters.AddWithValue("oid", NpgsqlTypes.NpgsqlDbType.Oid, oid);
            if (!planning)
            {
                cmd.CommandText = $"""
                    SET LOCAL lock_timeout='500ms';
                    SELECT pg_advisory_xact_lock(hashtextextended(@schema,0));
                    LOCK TABLE {part} IN SHARE ROW EXCLUSIVE MODE;
                    LOCK TABLE ONLY {branch}, {leaf} IN ACCESS EXCLUSIVE MODE
                    """;
                await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }
            cmd.CommandText = $"""
                SELECT 1 FROM {schema}.__sa_file_periods p JOIN {schema}.__sa_file_tenants t USING(root,tenant)
                  JOIN pg_inherits i ON i.inhrelid=p.leaf
                WHERE root=@root AND tenant=@tenant AND period=@period AND status='active'
                  AND p.leaf=@oid AND p.leaf=to_regclass(@leaf) AND i.inhparent=to_regclass(@branch)
                  AND NOT EXISTS (SELECT FROM {part} WHERE tenant_id=@tenant AND data_period=@period)
                  AND NOT EXISTS (SELECT FROM {leaf})
                """;
            return await cmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) == null
                ? new(false, "not_empty_or_detached") : new(true, "empty");
        }
    }
}
