using Npgsql;
using Sa.Outbox.PostgreSql.Configuration;
using Sa.Partitional.PostgreSql;

namespace Sa.Outbox.PostgreSql.Partitional;

internal sealed partial class OutboxRetirementGuard
{
    internal Task<string> MessagesAsync(NpgsqlCommand cmd, string leaf, PartByRangeInfo partition, bool planning, CancellationToken ct)
        => CheckMessagesAsync(cmd, leaf, partition, planning, false, ct);

    private async Task<string> CheckMessagesAsync(NpgsqlCommand cmd, string leaf, PartByRangeInfo partition, bool planning, bool requireProof, CancellationToken ct)
    {
        if (routes.Length == 0 || partition.PartValues.Count != 2 || hasUnknownGroup?.Invoke() == true) return "unknown_subscriptions";
        Bind(cmd, leaf, partition);
        if (!planning && !await TryCoordinateAsync(cmd, ct).ConfigureAwait(false)) return "busy";
        if (requireProof && !await SealAsync(cmd, ct).ConfigureAwait(false)) return "busy";
        if (await ExistsAsync(cmd, RoutesMismatchSql, ct).ConfigureAwait(false)) return "subscription_mismatch";
        // Recheck active primaries even for persisted proofs, before the final lock.
        if (await HasActiveAsync(cmd, requireProof, ct).ConfigureAwait(false)) return "unfinished_task";
        if (await ExistsAsync(cmd, CachedSql, ct).ConfigureAwait(false)) return "cached";
        if (requireProof) return "proof_invalidated";
        if (await ExistsAsync(cmd, OffsetSql(leaf), ct).ConfigureAwait(false)) return "missing_route_or_offset";
        if (await ExistsAsync(cmd, MissingSql(leaf), ct).ConfigureAwait(false)) return "missing_task";
        if (!planning)
        {
            if (!await ExistsAsync(cmd, ArmedSql, ct).ConfigureAwait(false)) return "not_armed";
            cmd.CommandText = SaveSql(leaf);
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        return "complete";
    }

    private async Task<bool> HasActiveAsync(NpgsqlCommand cmd, bool requireProof, CancellationToken ct)
        => !requireProof && await ExistsAsync(cmd, ActiveSql, ct).ConfigureAwait(false);

    private static async Task<bool> ExistsAsync(NpgsqlCommand cmd, string sql, CancellationToken ct)
    {
        cmd.CommandText = sql;
        return await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false) is true;
    }

    internal void Bind(NpgsqlCommand cmd, string leaf, PartByRangeInfo partition)
    {
        var period = partition.PartBy.GetRange(partition.FromDate);
        cmd.Parameters.Clear();
        cmd.Parameters.AddWithValue("root", settings.GetQualifiedMsgTableName());
        cmd.Parameters.AddWithValue("leaf", leaf);
        cmd.Parameters.AddWithValue("tenant", checked((int)(long)partition.PartValues[0]));
        cmd.Parameters.AddWithValue("part", partition.PartValues[1].ToString()!);
        cmd.Parameters.AddWithValue("from", period.Start.ToUnixTimeSeconds());
        cmd.Parameters.AddWithValue("until", period.End.ToUnixTimeSeconds());
        cmd.Parameters.AddWithValue("parts", routes.Select(x => x.Part).ToArray());
        cmd.Parameters.AddWithValue("types", routes.Select(x => x.Type).ToArray());
        cmd.Parameters.AddWithValue("groups", routes.Select(x => x.Group).ToArray());
    }

    internal string ActiveSql
    {
        get
        {
            var t = settings.TaskQueue.Fields;
            return $"""
                SELECT EXISTS(SELECT FROM {settings.GetQualifiedTaskTableName()} t
                    WHERE t.{t.TenantId}=@tenant AND t.{t.MsgPart}=@part AND t.{t.TaskId}>0
                      AND t.{t.MsgCreatedAt}>=@from AND t.{t.MsgCreatedAt}<@until AND {Incomplete(settings, "t.")})
                """;
        }
    }

    private string RoutesMismatchSql => $"""
        WITH local_routes AS (SELECT * FROM unnest(@parts,@types,@groups)),
             registered AS (SELECT part,typ,grp FROM {Catalog} WHERE root=@root::regclass)
        SELECT EXISTS((TABLE registered EXCEPT TABLE local_routes) UNION ALL (TABLE local_routes EXCEPT TABLE registered))
        """;

    private string RoutesSql => $"""
        SELECT r.grp, ty.{settings.Type.Fields.TypeId} AS type_id
        FROM unnest(@parts,@types,@groups) AS r(part,typ,grp)
        JOIN {settings.GetQualifiedTypeTableName()} ty ON ty.{settings.Type.Fields.TypeName}=r.typ
        WHERE r.part=@part
        """;

    internal string OffsetSql(string leaf)
    {
        var m = settings.Message.Fields;
        var o = settings.Offset.Fields;
        return $"""
            WITH required AS ({RoutesSql}), high AS (
                SELECT {m.MsgPayloadType} AS typ, max({m.MsgSeq}) AS seq, min({m.MsgSeq}) AS low
                FROM {leaf} GROUP BY {m.MsgPayloadType})
            SELECT EXISTS(SELECT FROM high h
                LEFT JOIN required r ON h.typ=r.type_id
                LEFT JOIN {settings.GetQualifiedOffsetTableName()} o ON o.{o.TenantId}=@tenant AND o.{o.ConsumerGroup}=r.grp
                WHERE h.low<=0 OR r.grp IS NULL OR o.{o.GroupOffsetSeq} IS NULL OR o.{o.GroupOffsetSeq}<h.seq)
            """;
    }

    internal string MissingSql(string leaf)
    {
        var m = settings.Message.Fields;
        var t = settings.TaskQueue.Fields;
        return $"""
            WITH required AS ({RoutesSql}), completed AS (
                SELECT {t.MsgSeq} AS seq,{t.MsgId} AS msg,{t.MsgCreatedAt} AS created,
                       {t.MsgPayloadType} AS typ,{t.ConsumerGroup} AS grp
                FROM {settings.GetQualifiedTaskTableName()} WHERE {t.TenantId}=@tenant AND {t.MsgPart}=@part AND {t.TaskId}>0
                  AND {t.MsgCreatedAt}>=@from AND {t.MsgCreatedAt}<@until AND NOT {Incomplete(settings, "")})
            SELECT EXISTS(
                SELECT m.{m.MsgSeq},m.{m.MsgId},m.{m.MsgCreatedAt},m.{m.MsgPayloadType},r.grp
                FROM {leaf} m JOIN required r ON r.type_id=m.{m.MsgPayloadType}
                EXCEPT SELECT seq,msg,created,typ,grp FROM completed)
            """;
    }

}
