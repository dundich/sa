using Npgsql;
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
        await using var connection = await database.OpenDbConnectionAsync(ct).ConfigureAwait(false);
        await using var tx = await connection.BeginTransactionAsync(ct).ConfigureAwait(false);
        await using var cmd = new NpgsqlCommand("SELECT pg_advisory_xact_lock(hashtextextended(@schema,0))", connection, tx);
        cmd.Parameters.AddWithValue("schema", _schema);
        cmd.Parameters.AddWithValue("root", _name);
        cmd.Parameters.AddWithValue("tenant", tenant);
        cmd.Parameters.AddWithValue("period", month);
        cmd.Parameters.AddWithValue("leaf", leaf);
        cmd.Parameters.AddWithValue("branch", branch);
        cmd.Parameters.AddWithValue("oid", NpgsqlTypes.NpgsqlDbType.Oid, oid);
        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        cmd.CommandText = $"""
            SELECT 1 FROM {_schema}.__sa_file_periods p JOIN {_schema}.__sa_file_tenants t USING(root,tenant)
              JOIN pg_inherits i ON i.inhrelid=p.leaf
            WHERE root=@root AND tenant=@tenant AND period=@period AND status='active'
              AND p.leaf=@oid AND p.leaf=to_regclass(@leaf) AND i.inhparent=to_regclass(@branch)
            """;
        if (await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false) == null) return;
        cmd.CommandText = $"""
            LOCK TABLE {part} IN SHARE ROW EXCLUSIVE MODE;
            LOCK TABLE ONLY {branch}, {leaf} IN ACCESS EXCLUSIVE MODE;
            SELECT 1 WHERE NOT EXISTS (SELECT FROM {part} WHERE tenant_id=@tenant AND data_period=@period)
                       AND NOT EXISTS (SELECT FROM {leaf})
            """;
        if (await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false) == null) return;
        cmd.CommandText = $"""
            ALTER TABLE {branch} DETACH PARTITION {leaf};
            DROP TABLE {leaf};
            DELETE FROM {_schema}.__sa_file_periods WHERE root=@root AND tenant=@tenant AND period=@period
            """;
        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        await tx.CommitAsync(ct).ConfigureAwait(false);
    }
}
