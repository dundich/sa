using Npgsql;
using Sa.Data.PostgreSql;

namespace Sa.HybridFileStorage.Postgres;

internal sealed partial class PostgresFileStorage
{
    // Connection strings cannot prove database identity. Mark this exact transaction and
    // require the destination pool to see its lock in its own database under the same role.
    private static async Task VerifyDatabaseAsync(NpgsqlConnection source, IPgDataSource destination, CancellationToken ct)
    {
        const string markSql = """
            SELECT pg_backend_pid(), current_user::text, session_user::text, pg_try_advisory_xact_lock(@key)
            """;
        const string verifySql = """
            SELECT current_user::text = @role AND session_user::text = @login AND EXISTS (
                SELECT 1 FROM pg_catalog.pg_locks l
                WHERE l.locktype='advisory' AND l.granted AND l.pid=@pid AND l.objsubid=1
                  AND l.database=(SELECT oid FROM pg_catalog.pg_database WHERE datname=current_database())
                  AND ((l.classid::bigint << 32) | l.objid::bigint)=@key)
            """;
        long key = Random.Shared.NextInt64();
        await using var mark = new NpgsqlCommand(markSql, source);
        mark.Parameters.AddWithValue("key", key);
        await using var reader = await mark.ExecuteReaderAsync(ct).ConfigureAwait(false);
        if (!await reader.ReadAsync(ct).ConfigureAwait(false) || !reader.GetBoolean(3))
            throw new IOException("Unable to mark the PostgreSQL transfer transaction.");

        await using var peer = await destination.OpenDbConnectionAsync(ct).ConfigureAwait(false);
        await using var check = new NpgsqlCommand(verifySql, peer);
        check.Parameters.AddWithValue("pid", reader.GetInt32(0));
        check.Parameters.AddWithValue("role", reader.GetString(1));
        check.Parameters.AddWithValue("login", reader.GetString(2));
        check.Parameters.AddWithValue("key", key);
        if (await check.ExecuteScalarAsync(ct).ConfigureAwait(false) is not true)
            throw new NotSupportedException("Atomic access moves require the same PostgreSQL database and role.");
    }
}
