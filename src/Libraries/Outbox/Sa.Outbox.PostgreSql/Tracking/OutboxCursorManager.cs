using Npgsql;
using Sa.Data.PostgreSql;
using Sa.Outbox.PostgreSql.Configuration;
using Sa.Outbox.PostgreSql.Partitional;
using System.Runtime.CompilerServices;

namespace Sa.Outbox.PostgreSql.Tracking;

internal sealed class OutboxCursorManager(IPgDataSource source, PgOutboxSettings settings, OutboxRoute[] routes, TimeProvider clock)
    : IOutboxCursorManager
{
    private readonly PgOutboxTableSettings _tables = settings.TableSettings;

    public Task<OutboxCursor?> GetAsync(int tenantId, string consumerGroup, CancellationToken cancellationToken)
        => GetAsync(tenantId, consumerGroup, new(), cancellationToken);

    public Task<OutboxCursor?> GetAsync(int tenantId, string consumerGroup, OutboxCursorQuery query, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(consumerGroup);
        if (query.TenantId.HasValue && query.TenantId != tenantId) throw new ArgumentException("Conflicting tenants.", nameof(query));
        return ReadAsync(query with { TenantId = tenantId }, consumerGroup, null, cancellationToken).FirstOrDefaultAsync(cancellationToken).AsTask();
    }

    public IAsyncEnumerable<OutboxCursor> EnumerateAsync(CancellationToken cancellationToken) => EnumerateAsync(new(), cancellationToken);
    public IAsyncEnumerable<OutboxCursor> EnumerateAsync(OutboxCursorQuery query, CancellationToken cancellationToken)
        => ReadAsync(query, null, null, cancellationToken);

    internal IAsyncEnumerable<OutboxCursor> SampleAsync(OutboxCursorQuery query, bool taskAge, CancellationToken cancellationToken)
        => ReadAsync(query, null, taskAge, cancellationToken);

    private async IAsyncEnumerable<OutboxCursor> ReadAsync(OutboxCursorQuery query, string? group,
        bool? sampleTaskAge, [EnumeratorCancellation] CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        await using var connection = await source.OpenDbConnectionAsync(ct).ConfigureAwait(false);
        var now = clock.GetUtcNow();
        await using var cmd = new NpgsqlCommand(null, connection);
        var o = _tables.Offset.Fields;
        string filter = "TRUE";
        if (query.TenantId is { } tenant)
        {
            filter += $" AND {o.TenantId}=@tenant";
            cmd.Parameters.AddWithValue("tenant", tenant);
        }
        if (group != null)
        {
            filter += $" AND {o.ConsumerGroup}=@group";
            cmd.Parameters.AddWithValue("group", group);
        }
        string offsets = $"""
            SELECT {o.TenantId} AS tenant,{o.ConsumerGroup} AS grp,{o.GroupOffsetSeq} AS pos,{o.GroupUpdatedAt} AS updated
            FROM {_tables.GetQualifiedOffsetTableName()} WHERE {filter}
            """;
        bool taskAge = sampleTaskAge ?? query.IncludeLagAge;
        bool extra = query.IncludeMessageCount || query.IncludeTaskCount || query.IncludeLagAge || taskAge || query.IncludeSequenceBounds;
        string sql = extra ? Statistics(cmd, offsets, query, now, sampleTaskAge) : offsets;
        cmd.CommandText = sampleTaskAge.HasValue ? PgSampler.ReadPrefix + sql : sql;
        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            ct.ThrowIfCancellationRequested();
            var cursor = new OutboxCursor(reader.GetInt32(0), reader.GetString(1), reader.GetInt64(2),
                reader.IsDBNull(3) ? null : reader.GetFieldValue<DateTimeOffset>(3));
            yield return extra ? Enrich(cursor, reader, now) : cursor;
        }
    }

    private static OutboxCursor Enrich(OutboxCursor cursor, NpgsqlDataReader reader, DateTimeOffset now)
    {
        long? Number(int i) => reader.IsDBNull(i) ? null : reader.GetInt64(i);
        TimeSpan? Age(int i) => Number(i) is { } seconds ? TimeSpan.FromSeconds(Math.Max(0, now.ToUnixTimeSeconds() - seconds)) : null;
        return cursor with
        {
            FirstAvailableSequence = Number(4),
            LastAvailableSequence = Number(5),
            PendingMessageCount = Number(6),
            PendingTaskCount = Number(7),
            OldestPendingMessageAge = Age(8),
            OldestPendingTaskAge = Age(9),
        };
    }

    private string Statistics(NpgsqlCommand cmd, string offsets, OutboxCursorQuery q, DateTimeOffset now, bool? sampleTaskAge)
    {
        var consume = settings.ConsumeSettings;
        cmd.Parameters.AddWithValue("groups", routes.Select(r => r.Group).ToArray());
        cmd.Parameters.AddWithValue("parts", routes.Select(r => r.Part).ToArray());
        cmd.Parameters.AddWithValue("types", routes.Select(r => r.Type).ToArray());
        cmd.Parameters.AddWithValue("dates", routes.Select(r => Math.Max(
            new DateTimeOffset(now.UtcDateTime.Date, TimeSpan.Zero).ToUnixTimeSeconds() - (long)r.Lookback.TotalSeconds,
            consume.TryGetDateFloor(r.Group, out var date) ? date.ToUnixTimeSeconds() : long.MinValue)).ToArray());
        var ty = _tables.Type.Fields;
        string taskJoin = sampleTaskAge == true
            ? SampleTaskAges()
            : $"LEFT JOIN LATERAL ({Tasks(q, sampleTaskAge ?? q.IncludeLagAge)}) t ON r.typ IS NOT NULL";
        return $"""
            WITH route AS (
                SELECT a.grp,a.part,a.since,t.{ty.TypeId} AS typ
                FROM unnest(@groups,@parts,@types,@dates) a(grp,part,name,since)
                JOIN {_tables.GetQualifiedTypeTableName()} t ON t.{ty.TypeName}=a.name)
            SELECT o.*,min(m.lo),max(m.hi),sum(m.pending)::bigint,sum(t.pending)::bigint,min(m.oldest),min(t.oldest)
            FROM ({offsets}) o LEFT JOIN route r ON o.grp=r.grp
            LEFT JOIN LATERAL ({Messages(q)}) m ON r.typ IS NOT NULL
            {taskJoin}
            GROUP BY o.tenant,o.grp,o.pos,o.updated
            """;
    }

    private string Messages(OutboxCursorQuery q)
    {
        var m = _tables.Message.Fields;
        var bounds = q.IncludeSequenceBounds ? $"min({m.MsgSeq}) AS lo,max({m.MsgSeq}) AS hi" : "NULL::bigint AS lo,NULL::bigint AS hi";
        // Only a bounds request needs rows at or below the offset. Otherwise seek on msg_seq.
        string pending = $"{m.MsgSeq}>o.pos";
        string filter = q.IncludeSequenceBounds ? $" FILTER(WHERE {pending})" : "";
        string seek = q.IncludeSequenceBounds ? "" : $" AND {pending}";
        var count = q.IncludeMessageCount ? $"count(*){filter}" : "NULL::bigint";
        var age = q.IncludeLagAge ? $"min({m.MsgCreatedAt}){filter}" : "NULL::bigint";
        string select = $"SELECT {bounds},{count} AS pending,{age} AS oldest";
        if (!q.IncludeMessageCount && !q.IncludeLagAge && !q.IncludeSequenceBounds) return select;
        return $"""
            {select} FROM {_tables.GetQualifiedMsgTableName()}
            WHERE {m.TenantId}=o.tenant AND {m.MsgPart}=r.part AND {m.MsgPayloadType}=r.typ
              AND {m.MsgCreatedAt}>=r.since{seek}
            """;
    }

    // A sampler reads every cursor. Aggregate active tasks once instead of opening a
    // correlated scan for each route. Interactive queries keep their selective predicates.
    private string SampleTaskAges()
    {
        var t = _tables.TaskQueue.Fields;
        return $"""
            LEFT JOIN (
                SELECT {t.TenantId} AS tenant, {t.ConsumerGroup} AS grp, {t.MsgPart} AS part,
                       {t.MsgPayloadType} AS typ, min({t.TaskCreatedAt}) AS oldest, NULL::bigint AS pending
                FROM {_tables.GetQualifiedTaskTableName()}
                WHERE {t.DeliveryStatusCode} IN (0,100,103,104,400)
                GROUP BY 1,2,3,4
            ) t ON t.tenant=o.tenant AND t.grp=o.grp AND t.part=r.part AND t.typ=r.typ
            """;
    }

    private string Tasks(OutboxCursorQuery q, bool taskAge)
    {
        var t = _tables.TaskQueue.Fields;
        string count = q.IncludeTaskCount ? "count(*)" : "NULL::bigint";
        string age = taskAge ? $"min({t.TaskCreatedAt})" : "NULL::bigint";
        string select = $"SELECT {count} AS pending,{age} AS oldest";
        if (!q.IncludeTaskCount && !taskAge) return select;
        return $"""
            {select} FROM {_tables.GetQualifiedTaskTableName()}
            WHERE {t.TenantId}=o.tenant AND {t.ConsumerGroup}=o.grp AND {t.MsgPart}=r.part AND {t.MsgPayloadType}=r.typ
              AND {t.DeliveryStatusCode} IN (0,100,103,104,400)
            """;
    }
}
