using Npgsql;
using Sa.Data.PostgreSql;
using Sa.Outbox.PostgreSql.Configuration;
using Sa.Outbox.PostgreSql.Tracking;
using Sa.Partitional.PostgreSql;

namespace Sa.Outbox.PostgreSql.Partitional;

internal sealed class OutboxLossGuard(PgOutboxSettings options, TimeProvider clock, Func<IPartitionManager> manager,
    OutboxRetirementGuard coordinator, bool messages, IPartitionCleanupGuard? inner)
    : IPartitionCleanupGuard, IPartitionCleanupPreparation
{
    private static readonly PartitionCleanupDecision Ready = new(true, "expired");
    private readonly IPartitionCleanupPreparation? _steps = inner as IPartitionCleanupPreparation;
    private readonly PgOutboxTableSettings _tables = options.TableSettings;
    internal static string[] Fields =>
    [
        "loss_id bigserial", "tenant_id int NOT NULL", "consumer_group text NOT NULL", "msg_part text NOT NULL",
        "msg_type bigint NOT NULL", "period_start bigint NOT NULL", "period_end bigint NOT NULL",
        "source text NOT NULL", "reason text NOT NULL", "lost_count bigint NOT NULL CHECK (lost_count>0)"
    ];

    public ValueTask EnsureDependenciesAsync(CancellationToken cancellationToken)
        => new(manager().EnsureRangeAsync(options.Partitions.LostName(_tables), clock.GetUtcNow(), cancellationToken));

    public ValueTask<PartitionCleanupDecision> ArmAsync(PartitionCleanupContext context, CancellationToken cancellationToken)
        => _steps?.ArmAsync(context, cancellationToken) ?? ValueTask.FromResult(Ready);

    public ValueTask<PartitionCleanupDecision> PrepareAsync(PartitionCleanupContext context, CancellationToken cancellationToken)
        => _steps?.PrepareAsync(context, cancellationToken) ?? ValueTask.FromResult(Ready);

    public ValueTask ReleaseAsync(uint leafOid, PgTransaction transaction, CancellationToken cancellationToken)
        => _steps?.ReleaseAsync(leafOid, transaction, cancellationToken) ?? ValueTask.CompletedTask;

    public ValueTask<PartitionCleanupDecision> EvaluateAsync(PartitionCleanupContext context, CancellationToken cancellationToken)
        => inner?.EvaluateAsync(context, cancellationToken) ?? ValueTask.FromResult(Ready);

    public async ValueTask<PartitionCleanupDecision> BeforeLockAsync(PartitionCleanupContext context, CancellationToken cancellationToken)
    {
        if (_steps != null)
        {
            var decision = await _steps.BeforeLockAsync(context, cancellationToken).ConfigureAwait(false);
            if (!decision.Allowed) return decision;
        }
        var (tx, leaf, partition, _) = context;
        await using var cmd = new NpgsqlCommand(null, tx.Connection, tx.Transaction);
        coordinator.Bind(cmd, leaf, partition);
        var now = clock.GetUtcNow();
        cmd.Parameters.AddWithValue("detected", now.ToUnixTimeSeconds());
        cmd.CommandText = """
            SET LOCAL lock_timeout='80ms';
            SELECT pg_try_advisory_xact_lock(hashtextextended(@root,@tenant::bigint))
            """;
        if (await cmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is not true) return new(false, "busy");
        cmd.CommandText = $"LOCK TABLE {leaf} IN SHARE MODE NOWAIT";
        await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        if (messages && !await coordinator.BindLossRoutesAsync(cmd, options, now, cancellationToken).ConfigureAwait(false))
            return new(false, "busy");
        if (!await coordinator.RoutesMatchAsync(cmd, false, cancellationToken).ConfigureAwait(false))
            return new(false, "subscription_mismatch");
        string source = messages ? "Message" : "TaskQueue";
        cmd.CommandText = $"""
            INSERT INTO {OutboxLossReader.Name(options)}
                (tenant_id,consumer_group,msg_part,msg_type,period_start,period_end,source,reason,lost_count,detected_at)
            SELECT @tenant,grp,branch,typ,@from,@until,'{source}',reason,count(*),@detected
            FROM ({Tasks(leaf)}{(messages ? Missing(leaf) : "")}) affected
            GROUP BY grp,branch,typ,reason
            """;
        await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        return Ready;
    }

    private string Tasks(string leaf)
    {
        var t = _tables.TaskQueue.Fields;
        string reason = messages ? "message_removed" : "task_removed";
        string table = messages ? _tables.GetQualifiedTaskTableName() : leaf;
        string scope = messages
            ? $"AND q.{t.MsgPart}=@part AND q.{t.MsgCreatedAt}>=@from AND q.{t.MsgCreatedAt}<@until"
            : "";
        string originals = messages ? leaf : _tables.GetQualifiedMsgTableName();
        return $"""
            SELECT * FROM (
              SELECT q.{t.ConsumerGroup} AS grp,q.{t.MsgPart} AS branch,q.{t.MsgPayloadType} AS typ,
                  CASE WHEN q.{t.ParentTaskId} IS NOT NULL THEN 'replay_removed' ELSE '{reason}' END AS reason
              FROM {table} q
              WHERE q.{t.TenantId}=@tenant {scope} AND q.{t.DeliveryStatusCode} IN (0,100,103,104,400)
                AND EXISTS (SELECT FROM {originals} m WHERE {coordinator.Identity("q", "m")})
              FOR SHARE OF q NOWAIT
            ) active
            """;
    }

    private string Missing(string leaf)
    {
        var m = _tables.Message.Fields;
        var o = _tables.Offset.Fields;
        var ty = _tables.Type.Fields;
        // The loader commits creation and advancement together. Never infer absence
        // below a cursor: older task partitions, including completed rows, may be gone.
        return $"""

            UNION ALL
            SELECT DISTINCT_ROUTES.grp,@part,m.{m.MsgPayloadType},
                CASE WHEN m.{m.MsgCreatedAt}<DISTINCT_ROUTES.since THEN 'outside_lookback' ELSE 'not_created' END
            FROM {leaf} m JOIN {_tables.GetQualifiedTypeTableName()} ty ON ty.{ty.TypeId}=m.{m.MsgPayloadType}
            JOIN (SELECT DISTINCT * FROM unnest(@parts,@types,@groups,@dates,@floors)
                AS u(branch,typ,grp,since,first_date)) DISTINCT_ROUTES
                ON DISTINCT_ROUTES.branch=@part AND DISTINCT_ROUTES.typ=ty.{ty.TypeName}
            JOIN {_tables.GetQualifiedOffsetTableName()} o ON o.{o.TenantId}=@tenant AND o.{o.ConsumerGroup}=DISTINCT_ROUTES.grp
            WHERE m.{m.MsgSeq}>o.{o.GroupOffsetSeq}
              AND m.{m.MsgCreatedAt}>=DISTINCT_ROUTES.first_date
            """;
    }
}
