using Npgsql;
using Sa.Data.PostgreSql;
using System.Collections.Concurrent;
using System.Globalization;

namespace Sa.HybridFileStorage.Postgres;

[System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1001", Justification = "The gate has no native wait handle and must outlive concurrent waiters.")]
internal sealed partial class PostgresFileStorageTable(IPgDataSource database, PostgresFileStorageOptions options)
{
    internal const int NameMaxLength = 512;
    internal const int FileExtMaxLength = 64;
    private readonly ConcurrentDictionary<int, byte> _ready = new();
    private readonly SemaphoreSlim _gate = new(1);
    private readonly string _name = PostgresFileStorage.Qualify(options);
    private readonly string _schema = $"\"{options.SchemaName ?? PostgresFileStorageSchema.FallbackSchema}\"";
    private readonly string _layout = options.Indexed ? IndexedLayout.Identity(options) : options.PartitionMode == FilePartitionMode.TenantOnly ? "root" : options.PartitionMode.ToString();
    private uint? _root;
    private volatile bool _verified;

    // Destructive operations may run before local provisioning. Reads trust the configured table.
    internal async ValueTask<bool> OwnsTableAsync(CancellationToken ct)
    {
        if (_verified) return true;
        try
        {
            var owners = await database.ExecuteReaderListAsync(
                $"SELECT basket,status FROM {_schema}.__sa_file_tenants WHERE root=@root AND tenant=-1 AND (leaf IS NULL OR leaf=to_regclass(@root))",
                static row => (Basket: row.GetString(0), Layout: row.GetString(1)), [new NpgsqlParameter<string>("root", _name)], ct).ConfigureAwait(false);
            if (owners.Count == 0) return false;
            if (owners[0].Basket != options.Basket || owners[0].Layout != _layout) throw new InvalidOperationException("Table belongs to another basket.");
            _verified = true;
            return true;
        }
        catch (PostgresException ex) when (ex.SqlState is "42P01" or "3F000")
        {
            return false;
        }
    }

    internal Task EnsureAsync(int tenant, CancellationToken ct)
        => _ready.ContainsKey(tenant) ? Task.CompletedTask : ChangeAsync(tenant, TenantStorageOperation.Ensure, ct);

    internal async Task ChangeAsync(int tenant, TenantStorageOperation action, CancellationToken ct)
    {
        if (options.Indexed)
        {
            if (action != TenantStorageOperation.Ensure) throw new NotSupportedException("Indexed partitions are shared.");
            await EnsureIndexedAsync(default, DateTimeOffset.MinValue, ct).ConfigureAwait(false);
            return;
        }
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (action == TenantStorageOperation.Ensure && _ready.ContainsKey(tenant)) return;
            if (action != TenantStorageOperation.Ensure && !options.PartitionByTenant) throw new NotSupportedException();
            await using var connection = await database.OpenDbConnectionAsync(ct).ConfigureAwait(false);
            await using var tx = await connection.BeginTransactionAsync(ct).ConfigureAwait(false);
            await using var cmd = new NpgsqlCommand("SELECT pg_advisory_xact_lock(hashtextextended(@schema,0))", connection, tx);
            cmd.Parameters.AddWithValue("schema", _schema);
            cmd.Parameters.AddWithValue("root", _name);
            cmd.Parameters.AddWithValue("tenant", tenant);
            cmd.Parameters.AddWithValue("basket", options.Basket);
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            uint root = _root ?? await InitializeAsync(cmd, ct).ConfigureAwait(false);
            if (options.PartitionByTenant) await PartitionAsync(cmd, root, tenant, action, ct).ConfigureAwait(false);
            await tx.CommitAsync(ct).ConfigureAwait(false);
            _root = root;
            _verified = true;
            if (action == TenantStorageOperation.Ensure)
            {
                _ready[tenant] = 0;
            }
            else
            {
                _ready.TryRemove(tenant, out _);
                _months.TryRemove(tenant, out _);
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<uint> InitializeAsync(NpgsqlCommand cmd, CancellationToken ct)
    {
        string fields = options.Split
            ? "file_key uuid NOT NULL, data_period date NOT NULL"
            : "data bytea NOT NULL CHECK (size = octet_length(data))";
        cmd.Parameters.AddWithValue("layout", _layout);
        cmd.CommandText = $"""
            CREATE SCHEMA IF NOT EXISTS {_schema};
            CREATE TABLE IF NOT EXISTS {_name} (
                tenant_id int NOT NULL CHECK (tenant_id >= 0),
                path varchar({NameMaxLength}) COLLATE "C" NOT NULL,
                parent_path text COLLATE "C" GENERATED ALWAYS AS
                  (CASE WHEN strpos(path,'/')=0 THEN '' ELSE left(path,length(path)-strpos(reverse(path),'/')) END) STORED,
                file_name text COLLATE "C" GENERATED ALWAYS AS (reverse(split_part(reverse(path),'/',1))) STORED,
                extension varchar({FileExtMaxLength}) NOT NULL,
                size bigint NOT NULL,
                content_type text, metadata jsonb, version uuid NOT NULL,
                created_at timestamptz NOT NULL, modified_at timestamptz NOT NULL, expires_at timestamptz,
                {fields}, PRIMARY KEY (tenant_id,path)
            ) {(options.PartitionByTenant ? "PARTITION BY LIST (tenant_id)" : "")};
            CREATE TABLE IF NOT EXISTS {_schema}.__sa_file_tenants (
                root text NOT NULL, tenant int NOT NULL, basket text NOT NULL, leaf oid,
                status text NOT NULL, PRIMARY KEY(root,tenant));
            INSERT INTO {_schema}.__sa_file_tenants VALUES (@root,-1,@basket,NULL,@layout) ON CONFLICT DO NOTHING;
            SELECT c.oid FROM pg_class c JOIN {_schema}.__sa_file_tenants t ON t.root=@root AND t.tenant=-1
            WHERE c.oid=@root::regclass AND t.basket=@basket AND t.status=@layout
              AND EXISTS (SELECT FROM pg_attribute WHERE attrelid=c.oid AND attname='{(options.Split ? "data_period" : "data")}' AND NOT attisdropped)
              AND (c.relkind='p')=@partitioned
            """;
        cmd.Parameters.AddWithValue("partitioned", options.PartitionByTenant);
        if (await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false) is not uint root)
            throw new InvalidOperationException("Incompatible basket or partition layout.");
        if (options.Split) await InitializeDataAsync(cmd, root, ct).ConfigureAwait(false);
        string index = "sa_" + root.ToString(CultureInfo.InvariantCulture);
        string Create(string suffix, string fields) => $"CREATE INDEX IF NOT EXISTS {index}_{suffix} ON {_name} {fields};";
        cmd.CommandText = Create("created", "(tenant_id,created_at,path)") +
            (options.Split ? Create("period", "(tenant_id,data_period,file_key)") : "") +
            Create("expiry", "(expires_at) WHERE expires_at IS NOT NULL") +
            (options.IndexFolders ? Create("folder", "(tenant_id,parent_path,path)") : "") +
            (options.IndexExtension ? Create("extension", "(tenant_id,extension,path)") : "") +
            (options.IndexModifiedAt ? Create("modified", "(tenant_id,modified_at,path)") : "");
        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        return root;
    }

    private async Task PartitionAsync(NpgsqlCommand cmd, uint root, int tenant, TenantStorageOperation action, CancellationToken ct)
    {
        string part = FormattableString.Invariant($"{_schema}.sa_{root}_t{tenant}");
        string registry = $"{_schema}.__sa_file_tenants";
        cmd.Parameters.AddWithValue("part", part);
        cmd.CommandText = $"""
            SELECT status FROM {registry} WHERE root=@root AND tenant=@tenant
              AND (leaf=to_regclass(@part) OR status='dropped') FOR UPDATE
            """;
        var status = await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false) as string;
        if (status == "active" && action == TenantStorageOperation.Ensure) return;
        cmd.CommandText = (action, status) switch
        {
            (TenantStorageOperation.Ensure, null) => FormattableString.Invariant($"""
                CREATE TABLE {part} PARTITION OF {_name} FOR VALUES IN ({tenant});
                INSERT INTO {registry} VALUES (@root,@tenant,@basket,@part::regclass,'active')
                """),
            (TenantStorageOperation.Detach, "active") => $"""
                ALTER TABLE {_name} DETACH PARTITION {part};
                UPDATE {registry} SET status='detached' WHERE root=@root AND tenant=@tenant
                """,
            (TenantStorageOperation.Drop, "detached") => $"""
                DROP TABLE {part};
                UPDATE {registry} SET status='dropped' WHERE root=@root AND tenant=@tenant
                """,
            _ => throw new InvalidOperationException("Tenant partition transition denied.")
        };
        if (options.Split)
        {
            string sql = cmd.CommandText;
            cmd.Parameters.AddWithValue("dataRoot", _data);
            cmd.Parameters.AddWithValue("branch", part + "_data");
            if (action != TenantStorageOperation.Ensure)
                await VerifyBranchAsync(cmd, ct).ConfigureAwait(false);
            cmd.CommandText = sql + ";" + DataBranch(tenant, part, action);
        }
        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }
}
