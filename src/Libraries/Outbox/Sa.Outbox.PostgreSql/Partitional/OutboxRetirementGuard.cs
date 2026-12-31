using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Sa.Outbox.Delivery;
using Sa.Outbox.PlugServices;
using Sa.Outbox.PostgreSql.Configuration;
using Sa.Partitional.PostgreSql;
using System.Diagnostics;
using System.Diagnostics.Metrics;

namespace Sa.Outbox.PostgreSql.Partitional;

internal sealed partial class OutboxRetirementGuard(PgOutboxTableSettings settings, OutboxRoute[] routes, bool messages, Func<bool>? hasUnknownGroup = null)
    : IPartitionCleanupGuard
{
    private static readonly Meter Meter = new(PgOutboxMetrics.RetentionMeterName);
    private static readonly Histogram<double> Duration = Meter.CreateHistogram<double>("outbox.retention.duration", "ms");
    private static readonly Counter<long> Skipped = Meter.CreateCounter<long>("outbox.retention.skipped");
    private const string Success = "200,201,202,203,204";

    internal static OutboxRoute[] Routes(IServiceProvider services, string key)
    {
        var routes = OutboxProviderContext.GetRoutes(services, key)
            .Select(route => new OutboxRoute(route.Part, route.MessageType, route.Group, services, key))
            .OrderBy(x => x.Group, StringComparer.Ordinal).ToArray();

        // The loader filters by part and type, but advances one cursor per tenant and group.
        // A second route could advance past messages that the first route has not loaded yet.
        for (int i = 1; i < routes.Length; i++)
        {
            var previous = routes[i - 1];
            var current = routes[i];
            if (previous.Group != current.Group) continue;
            if (previous == current)
            {
                throw new InvalidOperationException(
                    $"PostgreSQL outbox provider '{key}' has multiple consumers for group '{current.Group}' " +
                    $"and route '{current.Part}/{current.Type}'. Register each group only once.");
            }
            throw new InvalidOperationException(
                $"PostgreSQL outbox provider '{key}' has one cursor per tenant for group '{current.Group}'. " +
                $"Use separate group IDs for '{previous.Part}/{previous.Type}' and '{current.Part}/{current.Type}'.");
        }
        return routes;
    }

    internal static string Incomplete(PgOutboxTableSettings settings, string alias)
    {
        var t = settings.TaskQueue.Fields;
        return $"({alias}{t.DeliveryStatusCode} NOT IN ({Success}) OR {alias}{t.DeliveryId}<=0 OR {alias}{t.MsgSeq}<=0)";
    }

    public ValueTask<PartitionCleanupDecision> EvaluateAsync(PartitionCleanupContext context, CancellationToken cancellationToken)
        => CheckAsync(context, false, false, cancellationToken);

    internal async ValueTask<PartitionCleanupDecision> CheckAsync(PartitionCleanupContext context, bool prepare, bool requireProof, CancellationToken cancellationToken)
    {
        var (transaction, qualifiedLeaf, partition, planning) = context;
        long start = Stopwatch.GetTimestamp();
        string result = "error";
        try
        {
            await using var cmd = new NpgsqlCommand(null, transaction.Connection, transaction.Transaction);
            if (messages && !planning && !prepare && !requireProof) await LockAsync(cmd, cancellationToken).ConfigureAwait(false);
            result = messages
                ? await CheckMessagesAsync(cmd, qualifiedLeaf, partition, planning, requireProof, cancellationToken).ConfigureAwait(false)
                : await TasksAsync(cmd, qualifiedLeaf, planning, cancellationToken).ConfigureAwait(false);
            return new(result is "complete" or "cached", result);
        }
        catch (PostgresException ex) when (ex.SqlState is "55P03" or "40P01" or "42P01")
        {
            result = ex.SqlState == "42P01" ? "missing_table" : "lock";
            return new(false, result);
        }
        finally
        {
            var tag = new KeyValuePair<string, object?>("reason", result);
            try { Duration.Record(Stopwatch.GetElapsedTime(start).TotalMilliseconds, tag); }
            catch (Exception) { /* Preserve the retention decision and any database failure. */ }
            if (result is not ("complete" or "cached"))
            {
                try { Skipped.Add(1, tag); }
                catch (Exception) { /* Listeners must not affect cleanup. */ }
            }
        }
    }

    internal async Task LockAsync(NpgsqlCommand cmd, CancellationToken ct)
    {
        // Acquire all locks in one order. Run checks as subsequent READ COMMITTED statements
        // so a writer that finished during the wait is visible to the check.
        cmd.CommandText = $"""
            SET LOCAL lock_timeout='80ms';
            LOCK TABLE {settings.GetQualifiedMsgTableName()}, {settings.GetQualifiedTaskTableName()},
                       {settings.GetQualifiedOffsetTableName()}, {settings.GetQualifiedTypeTableName()}, {Catalog}
                IN SHARE ROW EXCLUSIVE MODE;
            """;
        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    private string Catalog => settings.DatabaseSchemaName.EscapeIdentifier() + ".__sa_outbox_routes";

    private static string Literal(string value) => "E'" + value.Replace(@"\", @"\\", StringComparison.Ordinal)
        .Replace("'", "''", StringComparison.Ordinal) + "'";

    internal string MigrationSql(PgOutboxPartitions partitions)
    {
        if (partitions.ProtectMessages) return SupportSql;
        return partitions.Message.CheckDeliveries || partitions.TaskQueue.CheckTasks || partitions.Message.Losses || partitions.TaskQueue.Losses ? RegisterRoutesSql : "";
    }

    internal string RegisterRoutesSql
    {
        get
        {
            string root = Literal(settings.GetQualifiedMsgTableName());
            var entries = routes.Select(r => $"({root}::regclass,{Literal(r.Part)},{Literal(r.Type)},{Literal(r.Group)})");
            string insert = routes.Length == 0 ? "" : $"INSERT INTO {Catalog}(root,part,typ,grp) VALUES {string.Join(",", entries)} ON CONFLICT DO NOTHING;";
            return $"""
                CREATE TABLE IF NOT EXISTS {Catalog} (
                    root oid, part text, typ text, grp text, revision bigint GENERATED ALWAYS AS IDENTITY,
                    PRIMARY KEY(root,part,typ,grp));
                {insert}
                """;
        }
    }

    private string Snapshots => settings.DatabaseSchemaName.EscapeIdentifier() + ".__sa_outbox_snapshots";

    internal string SupportSql => $"""
        {RegisterRoutesSql}
        {EvidenceSql}
        """;

    internal async Task<bool> RoutesMatchAsync(NpgsqlCommand cmd, bool planning, CancellationToken ct)
    {
        if (routes.Length == 0 || hasUnknownGroup?.Invoke() == true) return false;
        if (!planning)
        {
            cmd.CommandText = $"LOCK TABLE {Catalog} IN SHARE MODE NOWAIT";
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        return !await ExistsAsync(cmd, RoutesMismatchSql, ct).ConfigureAwait(false);
    }

    private async Task<string> TasksAsync(NpgsqlCommand cmd, string leaf, bool planning, CancellationToken ct)
    {
        var t = settings.TaskQueue.Fields;
        cmd.CommandText = $"SELECT EXISTS(SELECT FROM {leaf} WHERE {Incomplete(settings, "")} AND NOT ({t.DeliveryStatusCode}=410 AND {t.DeliveryId}>0))";
        if (await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false) is true) return "unfinished_task";
        cmd.Parameters.AddWithValue("root", settings.GetQualifiedMsgTableName());
        cmd.Parameters.AddWithValue("parts", routes.Select(r => r.Part).ToArray());
        cmd.Parameters.AddWithValue("types", routes.Select(r => r.Type).ToArray());
        cmd.Parameters.AddWithValue("groups", routes.Select(r => r.Group).ToArray());
        if (!await RoutesMatchAsync(cmd, planning, ct).ConfigureAwait(false)) return "subscription_mismatch";
        return "complete";
    }

    internal string Identity(string task, string message)
    {
        var t = settings.TaskQueue.Fields;
        var m = settings.Message.Fields;
        return $"""
            {task}.{t.TenantId}={message}.{m.TenantId} AND {task}.{t.MsgPart}={message}.{m.MsgPart}
            AND {task}.{t.MsgSeq}={message}.{m.MsgSeq}
            AND {task}.{t.MsgCreatedAt}={message}.{m.MsgCreatedAt} AND {task}.{t.MsgPayloadType}={message}.{m.MsgPayloadType}
            """;
    }
}

internal sealed record OutboxRoute(string Part, string Type, string Group,
    IServiceProvider? Services = null, string ProviderKey = OutboxScope.DefaultKey)
{
    // Resolve only when measuring. Building partition metadata must not run user configuration.
    internal TimeSpan Lookback => Services?.GetService<IOutboxConsumerGroupCatalog>()?
        .GetSettings(new(ProviderKey, Group))?.LookbackInterval ?? TimeSpan.FromDays(7);
}
