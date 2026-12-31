using Microsoft.Extensions.DependencyInjection;
using Sa.Outbox.PlugServices;
using Sa.Outbox.PostgreSql.Configuration;
using Sa.Outbox.Telemetry;

namespace Sa.Outbox.PostgreSql.Tracking;

internal sealed partial class PgSampler
{
    private bool Tenant => _options.Cursors.IncludeTenantId ?? _options.Tags.TenantId;
    private bool ReportOffset => Tenant && _options.Tags.ConsumerGroup && _options.Tags.Provider;
    private OutboxMetricSeries Key(string name, string group, int? tenant, string? state = null)
        => new(name, Provider, _options.Tags.ConsumerGroup ? group : null, tenant, state);

    private static void Merge(Dictionary<OutboxMetricSeries, long> data, OutboxMetricSeries key, long? value, bool sum = false)
    {
        if (value is not { } number) return;
        long previous = data.GetValueOrDefault(key);
        data[key] = sum ? previous + number : Math.Max(number, previous);
    }

    private async Task<Dictionary<OutboxMetricSeries, long>> BacklogAsync(IReadOnlyCollection<OutboxBacklogTarget> groups, CancellationToken ct)
    {
        Dictionary<OutboxMetricSeries, long> data = [];
        var probe = services.GetRequiredKeyedService<IOutboxBacklogProbe>(key);
        if ((_options.Backlog.IncludeTenantId ?? _options.Tags.TenantId) && probe is PgOutboxBacklogProbe pg)
        {
            foreach (var (tenant, entry) in await pg.ByTenantAsync(groups, ct).ConfigureAwait(false)) Add(entry, tenant);
        }
        else
        {
            foreach (var entry in await probe.GetBacklogAsync(groups, ct).ConfigureAwait(false)) Add(entry, null);
        }
        return data;

        void Add(OutboxBacklogEntry entry, int? tenant)
        {
            Merge(data, Key("backlog.messages", entry.ConsumerGroup, tenant), entry.ReadyCount, true);
            Merge(data, Key("delivery.age", entry.ConsumerGroup, tenant), (long)entry.OldestAge.TotalSeconds);
        }
    }

    private void AddCursorRequests(List<Request> requests, Func<string, bool> observed, IReadOnlyCollection<OutboxBacklogTarget> groups)
    {
        var c = _options.Cursors;
        bool offset = Tenant && _options.Tags.ConsumerGroup && _options.Tags.Provider && observed("cursor.offset");
        bool idle = observed("cursor.idle.duration");
        bool taskAge = c.IncludeLagAge && observed("task.oldest.age");
        var query = new OutboxCursorQuery
        {
            IncludeMessageCount = c.IncludeMessageCount && observed("cursor.lag.messages"),
            IncludeLagAge = c.IncludeLagAge && observed("cursor.lag.age"),
        };
        if (offset || idle || query.IncludeMessageCount || query.IncludeLagAge || taskAge)
            requests.Add(new("cursors", c.RefreshInterval, ct => CursorsAsync(query, taskAge, ct)));
        if (c.IncludeTaskCount && (observed("task.active") || observed("task.expired_leases") || observed("task.outside_lookback")))
            requests.Add(new("tasks", c.RefreshInterval, ct => TasksAsync(groups, ct)));
    }


    private async Task<Dictionary<OutboxMetricSeries, long>> CursorsAsync(OutboxCursorQuery query, bool taskAge, CancellationToken ct)
    {
        var cursors = services.GetRequiredKeyedService<IOutboxCursorManager>(key);
        Dictionary<OutboxMetricSeries, long> data = [];
        var rows = cursors is OutboxCursorManager pg
            ? pg.SampleAsync(query, taskAge, ct)
            : cursors.EnumerateAsync(query with { IncludeLagAge = taskAge || query.IncludeLagAge }, ct);
        await foreach (var cursor in rows.ConfigureAwait(false))
        {
            OutboxMetricSeries Id(string name) => Key(name, cursor.ConsumerGroup, Tenant ? cursor.TenantId : null);
            if (ReportOffset) data[Id("cursor.offset")] = cursor.Offset;
            if (cursor.UpdatedAt is { } updated)
                Merge(data, Id("cursor.idle.duration"), (long)(clock.GetUtcNow() - updated).TotalSeconds);
            Merge(data, Id("cursor.lag.messages"), cursor.PendingMessageCount, true);
            Merge(data, Id("cursor.lag.age"), (long?)cursor.OldestPendingMessageAge?.TotalSeconds);
            Merge(data, Id("task.oldest.age"), (long?)cursor.OldestPendingTaskAge?.TotalSeconds);
        }
        return data;
    }

    private async Task<Dictionary<OutboxMetricSeries, long>> TasksAsync(IReadOnlyCollection<OutboxBacklogTarget> groups, CancellationToken ct)
    {
        Dictionary<OutboxMetricSeries, long> values = [];
        var tables = settings.TableSettings;
        var t = tables.TaskQueue.Fields;
        var now = clock.GetUtcNow();
        var sql = $"""
            SELECT q.{t.TenantId},q.{t.ConsumerGroup},q.{t.DeliveryStatusCode},count(*),
                count(*) FILTER(WHERE q.{t.DeliveryStatusCode}=100 AND q.{t.TaskLockExpiresOn}<@now),
                count(*) FILTER(WHERE (q.{t.MsgCreatedAt}<g.since OR q.{t.TaskCreatedAt}<g.since) AND q.{t.ParentTaskId} IS NULL)
            FROM {tables.GetQualifiedTaskTableName()} q
            JOIN unnest(@groups,@since) g(grp,since) ON q.{t.ConsumerGroup}=g.grp
            WHERE q.{t.DeliveryStatusCode} IN (0,100,103,104,400) GROUP BY 1,2,3
            """;
        await using var connection = await Source.OpenDbConnectionAsync(ct).ConfigureAwait(false);
        await using var cmd = new Npgsql.NpgsqlCommand(ReadPrefix + sql, connection);
        cmd.Parameters.AddWithValue("groups", groups.Select(g => g.ConsumerGroup).ToArray());
        cmd.Parameters.AddWithValue("since", groups.Select(g =>
            new DateTimeOffset(now.UtcDateTime.Date, TimeSpan.Zero).Subtract(g.LookbackInterval).ToUnixTimeSeconds()).ToArray());
        cmd.Parameters.AddWithValue("now", now.ToUnixTimeSeconds());
        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            int? tenant = Tenant ? reader.GetInt32(0) : null;
            var group = reader.GetString(1);
            string state = reader.GetInt32(2) switch
            {
                0 => "pending",
                100 => "processing",
                103 => "postponed",
                104 => "retry",
                _ => "warn"
            };
            Merge(values, Key("task.active", group, tenant, state), reader.GetInt64(3), true);
            Merge(values, Key("task.expired_leases", group, tenant), reader.GetInt64(4), true);
            Merge(values, Key("task.outside_lookback", group, tenant), reader.GetInt64(5), true);
        }
        return values;
    }
}
