using Npgsql;
using Sa.Outbox.PostgreSql.Configuration;
using Sa.Outbox.PostgreSql.Services;
using Sa.Partitional.PostgreSql;

namespace Sa.Outbox.PostgreSql.Partitional;

internal sealed partial class OutboxRetirementGuard
{
    // Old installations may have the experimental trigger. Only remove the library function binding.
    internal string RemoveGateSql => $"""
        DO $upgrade$
        BEGIN
            IF EXISTS (SELECT FROM pg_trigger t JOIN pg_proc f ON f.oid=t.tgfoid
                WHERE t.tgrelid={Literal(settings.GetQualifiedTaskTableName())}::regclass
                AND t.tgname='__sa_task_gate' AND f.proname={Literal("gate_" + settings.TaskQueue.TableName)}
                AND f.pronamespace=(SELECT oid FROM pg_namespace WHERE nspname={Literal(settings.DatabaseSchemaName)})) THEN
                DROP TRIGGER __sa_task_gate ON {settings.GetQualifiedTaskTableName()};
            END IF;
        END $upgrade$;
        """;

    internal async ValueTask<PartitionCleanupDecision> ProtectRowsAsync(PartitionCleanupContext context, CancellationToken ct)
    {
        var (tx, leaf, partition, _) = context;
        var t = settings.TaskQueue.Fields;
        await using var cmd = new NpgsqlCommand(null, tx.Connection, tx.Transaction);
        Bind(cmd, leaf, partition);
        // A concurrent UPDATE either commits before this snapshot, fails NOWAIT or waits
        // until DDL commit. Only primary rows of this source period are locked.
        string sql = $"""
            SET LOCAL lock_timeout='80ms';
            SELECT coalesce(bool_or(incomplete),false) FROM (
                SELECT {Incomplete(settings, "q.")} AS incomplete
                FROM {settings.GetQualifiedTaskTableName()} q
                WHERE q.{t.TenantId}=@tenant AND q.{t.MsgPart}=@part AND q.{t.ParentTaskId} IS NULL
                  AND q.{t.MsgCreatedAt}>=@from AND q.{t.MsgCreatedAt}<@until
                FOR SHARE NOWAIT) protected_tasks
            """;
        bool active = await ExistsAsync(cmd, sql, ct).ConfigureAwait(false);
        return new(!active, active ? "unfinished_task" : "ready");
    }

    internal async Task<bool> BindLossRoutesAsync(NpgsqlCommand cmd, PgOutboxSettings options, DateTimeOffset now, CancellationToken ct)
    {
        var consume = options.ConsumeSettings;
        long day = new DateTimeOffset(now.UtcDateTime.Date, TimeSpan.Zero).ToUnixTimeSeconds();
        cmd.Parameters.AddWithValue("dates", routes.Select(r => day - (long)r.Lookback.TotalSeconds).ToArray());
        cmd.Parameters.AddWithValue("floors", routes.Select(r => consume.TryGetDateFloor(r.Group, out var date)
            ? date.ToUnixTimeSeconds() : long.MinValue).ToArray());
        return await SealAsync(cmd, ct).ConfigureAwait(false);
    }

    // Cursor advancement and primary task insertion commit together under this same lock.
    // Once successful, a primary cannot be reactivated. Replays always get distinct IDs.
    private async Task<bool> SealAsync(NpgsqlCommand cmd, CancellationToken ct)
    {
        var o = settings.Offset.Fields;
        int tenant = (int)(cmd.Parameters["tenant"].Value ?? throw new InvalidOperationException("Missing tenant."));
        string part = (string)(cmd.Parameters["part"].Value ?? throw new InvalidOperationException("Missing part."));
        var keys = routes.Where(r => r.Part == part)
            .Select(r => OutboxTaskLoader.CalculateLockKey(new(r.Group, tenant))).Distinct().ToArray();
        cmd.Parameters.AddWithValue("keys", keys);
        if (!await ExistsAsync(cmd, "SELECT NOT EXISTS(SELECT FROM unnest(@keys) k WHERE NOT pg_try_advisory_xact_lock(k::bigint))", ct)
            .ConfigureAwait(false))
        {
            return false;
        }
        cmd.CommandText = $"""
            SET LOCAL lock_timeout='80ms';
            LOCK TABLE {Catalog}, {settings.GetQualifiedTypeTableName()} IN SHARE MODE;
            SELECT 1 FROM {settings.GetQualifiedOffsetTableName()}
                WHERE {o.TenantId}=@tenant AND {o.ConsumerGroup}=ANY(@groups) FOR SHARE NOWAIT
            """;
        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        return true;
    }
}
