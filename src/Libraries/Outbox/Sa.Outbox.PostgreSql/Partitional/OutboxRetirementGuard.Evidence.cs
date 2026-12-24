using Npgsql;
using Sa.Outbox.PostgreSql.Configuration;
using Sa.Partitional.PostgreSql;

namespace Sa.Outbox.PostgreSql.Partitional;

internal sealed partial class OutboxRetirementGuard
{
    private string Invalidate => settings.DatabaseSchemaName.EscapeIdentifier() + ".__sa_invalidate_snapshot";
    private const string Signature = "ARRAY[@parts,@types,@groups]::text[]";

    // Only expired candidate leaves get a trigger. The hot partitions have no write-time hooks.
    private string EvidenceSql => $"""
        CREATE TABLE IF NOT EXISTS {Snapshots} (
            root oid, leaf oid, subscriptions text[], node oid, PRIMARY KEY(root,leaf));
        ALTER TABLE {Snapshots} ADD COLUMN IF NOT EXISTS node oid;
        ALTER TABLE {Snapshots} ADD COLUMN IF NOT EXISTS marks jsonb;
        ALTER TABLE {Snapshots} ADD COLUMN IF NOT EXISTS dirty boolean NOT NULL DEFAULT true;
        CREATE OR REPLACE FUNCTION {Invalidate}() RETURNS trigger LANGUAGE plpgsql
            SECURITY DEFINER SET search_path=pg_catalog AS $fn$
        BEGIN
            INSERT INTO {Snapshots}(root,leaf,dirty) VALUES (TG_ARGV[0]::regclass,TG_RELID,true)
            ON CONFLICT(root,leaf) DO UPDATE SET dirty=true;
            RETURN NULL;
        END $fn$;
        """;

    private string ArmedSql => $"""
        SELECT EXISTS(SELECT FROM pg_trigger WHERE tgrelid=@leaf::regclass
            AND tgname='__sa_closed_write' AND tgenabled='A' AND tgnargs=1)
            AND EXISTS(SELECT FROM {Snapshots} WHERE root=@root::regclass AND leaf=@leaf::regclass AND NOT dirty)
        """;

    private string CachedSql => $"""
        SELECT ({ArmedSql}) AND EXISTS(SELECT FROM {Snapshots} WHERE root=@root::regclass
            AND leaf=@leaf::regclass AND marks IS NOT NULL AND subscriptions={Signature} AND node=pg_relation_filenode(@leaf::regclass))
            AND NOT EXISTS ({OffsetCheck})
        """;

    private string OffsetCheck
    {
        get
        {
            var o = settings.Offset.Fields;
            return $"""
                WITH required AS ({RoutesSql})
                SELECT FROM {Snapshots} h
                CROSS JOIN LATERAL jsonb_each_text(h.marks) AS mark(typ,seq)
                LEFT JOIN required r ON r.type_id=mark.typ::bigint
                    LEFT JOIN {settings.GetQualifiedOffsetTableName()} o
                      ON o.{o.TenantId}=@tenant AND o.{o.ConsumerGroup}=r.grp
                WHERE h.root=@root::regclass AND h.leaf=@leaf::regclass
                    AND (r.grp IS NULL OR o.{o.GroupOffsetSeq} IS NULL OR o.{o.GroupOffsetSeq}<mark.seq::bigint)
                """;
        }
    }

    private string SaveSql(string leaf)
    {
        var m = settings.Message.Fields;
        return $"""
            UPDATE {Snapshots} SET subscriptions={Signature},node=pg_relation_filenode(@leaf::regclass),
                marks=(SELECT coalesce(jsonb_object_agg(typ,seq),jsonb_build_object()) FROM (
                    SELECT {m.MsgPayloadType} AS typ,max({m.MsgSeq}) AS seq FROM {leaf}
                    GROUP BY {m.MsgPayloadType}) AS high)
            WHERE root=@root::regclass AND leaf=@leaf::regclass AND NOT dirty
            """;
    }

    private static Task<bool> TryCoordinateAsync(NpgsqlCommand cmd, CancellationToken ct)
        => ExistsAsync(cmd, "SELECT pg_try_advisory_xact_lock(1935764831, @leaf::regclass::oid::int)", ct);

    internal async ValueTask<PartitionCleanupDecision> ArmAsync(PartitionCleanupContext context, CancellationToken ct)
    {
        var (tx, leaf, part, _) = context;
        await using var cmd = new NpgsqlCommand(null, tx.Connection, tx.Transaction);
        Bind(cmd, leaf, part);
        if (!await TryCoordinateAsync(cmd, ct).ConfigureAwait(false)) return new(false, "busy");
        if (await ExistsAsync(cmd, ArmedSql, ct).ConfigureAwait(false)) return new(true, "armed");
        cmd.CommandText = $"""
            LOCK TABLE {leaf} IN SHARE ROW EXCLUSIVE MODE;
            DROP TRIGGER IF EXISTS __sa_closed_write ON {leaf};
            CREATE TRIGGER __sa_closed_write AFTER INSERT OR UPDATE OR DELETE ON {leaf}
                FOR EACH ROW EXECUTE FUNCTION {Invalidate}('{settings.GetQualifiedMsgTableName().Replace("'", "''", StringComparison.Ordinal)}');
            ALTER TABLE {leaf} ENABLE ALWAYS TRIGGER __sa_closed_write;
            INSERT INTO {Snapshots}(root,leaf,dirty) VALUES (@root::regclass,@leaf::regclass,false)
            ON CONFLICT(root,leaf) DO UPDATE SET subscriptions=NULL,node=NULL,marks=NULL,dirty=false
            """;
        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        return new(true, "armed");
    }

    internal async Task FinalizeAsync(PartitionCleanupContext context, CancellationToken ct)
    {
        var (tx, leaf, part, _) = context;
        await using var cmd = new NpgsqlCommand($"""
            DROP TRIGGER __sa_closed_write ON {leaf};
            DELETE FROM {Snapshots} WHERE root=@root::regclass AND leaf=@leaf::regclass
            """, tx.Connection, tx.Transaction);
        Bind(cmd, leaf, part);
        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

}
