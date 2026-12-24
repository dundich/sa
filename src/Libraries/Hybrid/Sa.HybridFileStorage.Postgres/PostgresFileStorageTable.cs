using Npgsql;
using Sa.Data.PostgreSql;
using System.Collections.Concurrent;
using System.Globalization;

namespace Sa.HybridFileStorage.Postgres;

[System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1001", Justification = "The gate has no native wait handle and must outlive concurrent waiters.")]
internal sealed class PostgresFileStorageTable(IPgDataSource database, PostgresFileStorageOptions options)
{
    internal const int NameMaxLength = 512;
    internal const int FileExtMaxLength = 64;
    private readonly ConcurrentDictionary<int, byte> _ready = new();
    private readonly SemaphoreSlim _gate = new(1);
    private readonly string _name = PostgresFileStorage.Qualify(options);
    private readonly string _schema = $"\"{options.SchemaName ?? PostgresFileStorageSchema.FallbackSchema}\"";
    private uint? _root;
    private volatile bool _verified;

    // Destructive operations may run before local provisioning. Reads trust the configured table.
    internal async ValueTask<bool> OwnsTableAsync(CancellationToken ct)
    {
        if (_verified) return true;
        try
        {
            var owners = await database.ExecuteReaderListAsync(
                $"SELECT basket FROM {_schema}.__sa_file_tenants WHERE root=@root AND tenant=-1",
                static row => row.GetString(0), [new NpgsqlParameter<string>("root", _name)], ct).ConfigureAwait(false);
            if (owners.Count == 0) return false;
            if (owners[0] != options.Basket) throw new InvalidOperationException("Table belongs to another basket.");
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
            if (action == TenantStorageOperation.Ensure) _ready[tenant] = 0;
            else _ready.TryRemove(tenant, out _);
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<uint> InitializeAsync(NpgsqlCommand cmd, CancellationToken ct)
    {
        cmd.CommandText = $"""
            CREATE SCHEMA IF NOT EXISTS {_schema};
            CREATE TABLE IF NOT EXISTS {_name} (
                tenant_id int NOT NULL CHECK (tenant_id >= 0),
                path varchar({NameMaxLength}) COLLATE "C" NOT NULL,
                parent_path text COLLATE "C" GENERATED ALWAYS AS
                  (CASE WHEN strpos(path,'/')=0 THEN '' ELSE left(path,length(path)-strpos(reverse(path),'/')) END) STORED,
                file_name text COLLATE "C" GENERATED ALWAYS AS (reverse(split_part(reverse(path),'/',1))) STORED,
                extension varchar({FileExtMaxLength}) NOT NULL,
                size bigint NOT NULL CHECK (size = octet_length(data)),
                content_type text, metadata jsonb, version uuid NOT NULL,
                created_at timestamptz NOT NULL, modified_at timestamptz NOT NULL, expires_at timestamptz,
                data bytea NOT NULL, PRIMARY KEY (tenant_id,path)
            ) {(options.PartitionByTenant ? "PARTITION BY LIST (tenant_id)" : "")};
            CREATE TABLE IF NOT EXISTS {_schema}.__sa_file_tenants (
                root text NOT NULL, tenant int NOT NULL, basket text NOT NULL, leaf oid,
                status text NOT NULL, PRIMARY KEY(root,tenant));
            INSERT INTO {_schema}.__sa_file_tenants VALUES (@root,-1,@basket,NULL,'root') ON CONFLICT DO NOTHING;
            SELECT c.oid FROM pg_class c JOIN {_schema}.__sa_file_tenants t ON t.root=@root AND t.tenant=-1
            WHERE c.oid=@root::regclass AND t.basket=@basket AND (c.relkind='p')=@partitioned
            """;
        cmd.Parameters.AddWithValue("partitioned", options.PartitionByTenant);
        if (await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false) is not uint root)
            throw new InvalidOperationException("Incompatible basket or partition layout.");
        string index = "sa_" + root.ToString(CultureInfo.InvariantCulture);
        string Create(string suffix, string fields) => $"CREATE INDEX IF NOT EXISTS {index}_{suffix} ON {_name} {fields};";
        cmd.CommandText = Create("created", "(tenant_id,created_at,path)") +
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
        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }
}
