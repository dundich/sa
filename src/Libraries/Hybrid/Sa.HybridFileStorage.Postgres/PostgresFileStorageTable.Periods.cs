using Npgsql;
using System.Collections.Concurrent;
using System.Globalization;

namespace Sa.HybridFileStorage.Postgres;

internal sealed partial class PostgresFileStorageTable
{
    private readonly ConcurrentDictionary<int, DateOnly> _months = new();
    private readonly string _data = PostgresFileStorage.DataName(options);

    private async Task InitializeDataAsync(NpgsqlCommand cmd, uint root, CancellationToken ct)
    {
        cmd.Parameters.AddWithValue("data", _data);
        cmd.CommandText = $"SELECT leaf=to_regclass(@data) FROM {_schema}.__sa_file_tenants WHERE root=@root AND tenant=-2";
        var existing = await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false);
        if (existing is true) return;
        if (existing != null) throw new InvalidOperationException("Incompatible payload table.");
        string discard = FormattableString.Invariant($"{_schema}.sa_{root}_discard");
        cmd.CommandText = $"""
            CREATE TABLE {_data} (
                tenant_id int NOT NULL, data_period date NOT NULL, file_key uuid NOT NULL,
                size bigint NOT NULL CHECK(size=octet_length(data)), data bytea NOT NULL,
                PRIMARY KEY(tenant_id,data_period,file_key)
            ) PARTITION BY LIST(tenant_id);
            INSERT INTO {_schema}.__sa_file_tenants VALUES (@root,-2,@basket,@data::regclass,'data');
            CREATE TABLE IF NOT EXISTS {_schema}.__sa_file_periods (
                root text NOT NULL, tenant int NOT NULL, period date NOT NULL, leaf oid NOT NULL,
                PRIMARY KEY(root,tenant,period));
            CREATE FUNCTION {discard}() RETURNS trigger LANGUAGE plpgsql AS $body$
            BEGIN
                IF TG_OP='DELETE' OR OLD.file_key IS DISTINCT FROM NEW.file_key THEN
                    DELETE FROM {_data} WHERE tenant_id=OLD.tenant_id AND data_period=OLD.data_period AND file_key=OLD.file_key;
                END IF;
                RETURN NULL;
            END
            $body$;
            CREATE TRIGGER sa_discard AFTER DELETE OR UPDATE ON {_name}
                FOR EACH ROW EXECUTE FUNCTION {discard}();
            """;
        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    private async Task VerifyBranchAsync(NpgsqlCommand cmd, CancellationToken ct)
    {
        cmd.CommandText = $"""
            SELECT 1 FROM {_schema}.__sa_file_tenants WHERE root=@dataRoot AND tenant=@tenant
              AND leaf=to_regclass(@branch) AND basket=@basket FOR UPDATE
            """;
        if (await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false) == null)
            throw new InvalidOperationException("Unregistered payload partition.");
    }

    private string DataBranch(int tenant, string part, TenantStorageOperation action)
    {
        string branch = part + "_data";
        string permanent = options.PartitionMode == FilePartitionMode.TenantByExpiration
            ? $"CREATE TABLE {branch}_never PARTITION OF {branch} FOR VALUES FROM ('infinity') TO (MAXVALUE);" : "";
        return action switch
        {
            TenantStorageOperation.Ensure => FormattableString.Invariant($"""
                CREATE TABLE {branch} PARTITION OF {_data} FOR VALUES IN ({tenant}) PARTITION BY RANGE(data_period);
                INSERT INTO {_schema}.__sa_file_tenants VALUES (@dataRoot,@tenant,@basket,@branch::regclass,'payload');
                {permanent}
                ALTER TABLE {part} ADD FOREIGN KEY (tenant_id,data_period,file_key)
                    REFERENCES {branch}(tenant_id,data_period,file_key) DEFERRABLE INITIALLY DEFERRED;
                """),
            TenantStorageOperation.Detach => $"ALTER TABLE {_data} DETACH PARTITION {branch}",
            TenantStorageOperation.Drop => $"""
                DROP TABLE {branch};
                DELETE FROM {_schema}.__sa_file_tenants WHERE root=@dataRoot AND tenant=@tenant;
                DELETE FROM {_schema}.__sa_file_periods WHERE root=@root AND tenant=@tenant
                """,
            _ => throw new ArgumentOutOfRangeException(nameof(action))
        };
    }

    private static DateOnly Month(DateTimeOffset date)
    {
        var utc = date.UtcDateTime;
        return new DateOnly(utc.Year, utc.Month, 1);
    }

    internal async Task<DateOnly?> EnsureWriteAsync(int tenant, DateTimeOffset now, DateTimeOffset? expires, CancellationToken ct)
    {
        if (options.Indexed)
        {
            var placement = FilePlacement.For(options, now, expires);
            await EnsureIndexedAsync(placement, now, ct).ConfigureAwait(false);
            return placement.Data;
        }
        await EnsureAsync(tenant, ct).ConfigureAwait(false);
        if (!options.Split) return null;
        var date = options.PartitionMode == FilePartitionMode.TenantByWriteTime ? now : expires;
        if (date == null) return null;
        var month = Month(date.Value);
        bool cacheable = month >= Month(now);
        if (cacheable && _months.TryGetValue(tenant, out var cached) && cached == month) return month;
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!cacheable || !_months.TryGetValue(tenant, out cached) || cached != month)
            {
                await CreateMonthAsync(tenant, month, ct).ConfigureAwait(false);
                if (cacheable) _months[tenant] = month;
            }
            return month;
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task CreateMonthAsync(int tenant, DateOnly month, CancellationToken ct)
    {
        string part = FormattableString.Invariant($"{_schema}.sa_{_root}_t{tenant}");
        string branch = part + "_data";
        string leaf = branch + "_m" + month.ToString("yyyyMM", CultureInfo.InvariantCulture);
        string end = month == new DateOnly(9999, 12, 1) ? "infinity" : month.AddMonths(1).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        await using var connection = await database.OpenDbConnectionAsync(ct).ConfigureAwait(false);
        await using var tx = await connection.BeginTransactionAsync(ct).ConfigureAwait(false);
        await using var cmd = new NpgsqlCommand("SELECT pg_advisory_xact_lock(hashtextextended(@schema,0))", connection, tx);
        cmd.Parameters.AddWithValue("schema", _schema);
        cmd.Parameters.AddWithValue("root", _name);
        cmd.Parameters.AddWithValue("tenant", tenant);
        cmd.Parameters.AddWithValue("period", month);
        cmd.Parameters.AddWithValue("leaf", leaf);
        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        cmd.CommandText = $"""
            SELECT EXISTS(SELECT FROM {_schema}.__sa_file_periods WHERE root=@root AND tenant=@tenant AND period=@period)
            FROM {_schema}.__sa_file_tenants WHERE root=@root AND tenant=@tenant AND status='active'
            """;
        if (await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false) is not bool exists)
            throw new InvalidOperationException("Inactive tenant.");
        if (!exists)
        {
            cmd.CommandText = FormattableString.Invariant($"""
                LOCK TABLE {part} IN SHARE ROW EXCLUSIVE MODE;
                CREATE TABLE {leaf} PARTITION OF {branch} FOR VALUES FROM ('{month:yyyy-MM-dd}') TO ('{end}');
                INSERT INTO {_schema}.__sa_file_periods VALUES (@root,@tenant,@period,@leaf::regclass)
                """);
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        await tx.CommitAsync(ct).ConfigureAwait(false);
    }
}
