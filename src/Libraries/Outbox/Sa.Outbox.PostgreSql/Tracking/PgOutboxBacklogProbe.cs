using Npgsql;
using Sa.Data.PostgreSql;
using Sa.Extensions;
using Sa.Outbox.Partitional;
using Sa.Outbox.PlugServices;
using Sa.Outbox.PostgreSql.Commands;
using Sa.Outbox.PostgreSql.Configuration;
using Sa.Outbox.PostgreSql.SqlBuilder;

namespace Sa.Outbox.PostgreSql.Tracking;

/// <summary>
/// The PostgreSQL implementation of <see cref="IOutboxBacklogProbe"/>: one task-table query per
/// consumer group, aggregated over every tenant of the provider.
/// </summary>
/// <remarks>
/// <para>
/// The query is <see cref="SqlOutboxBuilder.SqlTrackBacklog"/> and its predicates mirror the rent
/// query — the status set, the group's lookback and the batching window all come from the caller's
/// <see cref="OutboxBacklogTarget"/>. Without that, a task older than the group's lookback (still in
/// the table until retention drops its partition) would be reported as backlog forever.
/// </para>
/// <para>
/// The window can be capped from configuration through
/// <see cref="Configuration.PgOutboxBacklogSettings.MaxTaskAge"/>, but only downwards: the effective
/// lower bound is the later of the group's own lookback and <c>now - MaxTaskAge</c>. That is a cost
/// trade-off for deployments where the full lookback across every tenant is too expensive to read
/// at the configured interval — a task older than the limit stops being counted, so the gauges under-report by
/// design when it is set.
/// </para>
/// <para>
/// The task table is created lazily on the first consumer-group load, so a fresh deployment is
/// reported as "no backlog" through <see cref="PgOutboxStorageTablesProbe"/> instead of failing with
/// <c>42P01</c>. "No backlog" is one <em>zero entry per requested group</em>, never an empty result:
/// an absent entry is how the gauges say "this provider cannot tell", and a deployment that simply
/// has nothing to deliver must not look like that.
/// </para>
/// <para>
/// The probe never writes. Its read goes through <see cref="PgOutboxStorageTablesProbe.ReadAsync"/>,
/// so a remembered "the task table exists" that went stale (the schema was recreated under a live
/// process) is discarded and the read re-runs once instead of failing every refresh until restart; a
/// table that is really gone then reads as "no backlog", like one that was never created. Any other
/// failure keeps the last sample published through the metrics loop, which repeats on the next tick.
/// </para>
/// </remarks>
internal sealed class PgOutboxBacklogProbe(
    IPgDataSource dataSource,
    SqlOutboxBuilder sql,
    PgOutboxStorageTablesProbe storage,
    IOutboxPartitionalSupport? partitionalSupport,
    PgOutboxBacklogSettings? backlogSettings = null,
    TimeProvider? timeProvider = null) : IOutboxBacklogProbe
{
    internal bool DetectTenantsFromMessages { get; init; }
    internal IReadOnlyDictionary<string, (string[] Parts, string[] Types)> Routes { get; init; }
        = new Dictionary<string, (string[], string[])>();

    private readonly TimeProvider _timeProvider = timeProvider ?? TimeProvider.System;
    private readonly TimeSpan? _maxTaskAge = backlogSettings?.MaxTaskAge;

    public ValueTask<IReadOnlyList<OutboxBacklogEntry>> GetBacklogAsync(
        IReadOnlyCollection<OutboxBacklogTarget> targets,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(targets);

        return GetBacklogCoreAsync(targets, cancellationToken);
    }

    private async ValueTask<IReadOnlyList<OutboxBacklogEntry>> GetBacklogCoreAsync(
        IReadOnlyCollection<OutboxBacklogTarget> targets,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (targets.Count == 0) return [];
        var tenants = await DiscoverAsync(cancellationToken).ConfigureAwait(false);
        if (tenants.Length == 0) return Zeroes(targets);
        var now = _timeProvider.GetUtcNow();
        return await ReadAvailableAsync(token => MeasureAllAsync(targets, tenants, now, token), cancellationToken)
            .ConfigureAwait(false) ?? Zeroes(targets);
    }

    private async ValueTask<int[]> DiscoverAsync(CancellationToken ct)
    {
        try
        {
            return await GetTenantIdsAsync(ct).ConfigureAwait(false);
        }
        catch (PostgresException ex) when (PgOutboxStorageTablesProbe.IsMissingRelation(ex))
        {
            return [];
        }
    }

    private async Task<T?> ReadAvailableAsync<T>(Func<CancellationToken, Task<T>> read, CancellationToken ct)
        where T : class
    {
        try
        {
            // Check once per refresh, including on retry after a warm probe went stale.
            return await storage.ReadAsync(async token =>
            {
                if (!await storage.ExistsAsync(PgOutboxStorageTable.Task, token).ConfigureAwait(false))
                    return null;
                return await read(token).ConfigureAwait(false);
            }, ct).ConfigureAwait(false);
        }
        catch (PostgresException ex) when (PgOutboxStorageTablesProbe.IsMissingRelation(ex))
        {
            return null;
        }
    }

    internal async Task<List<(int Tenant, OutboxBacklogEntry Entry)>> ByTenantAsync(
        IReadOnlyCollection<OutboxBacklogTarget> targets, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (targets.Count == 0) return [];
        var tenants = await DiscoverAsync(ct).ConfigureAwait(false);
        if (tenants.Length == 0) return [];
        var now = _timeProvider.GetUtcNow();
        var measured = await ReadAvailableAsync(async token =>
        {
            List<(int, OutboxBacklogEntry)> results = [];
            await using var connection = await dataSource.OpenDbConnectionAsync(token).ConfigureAwait(false);
            var entries = new Dictionary<int, OutboxBacklogEntry>();
            foreach (var target in targets)
            {
                entries.Clear();
                await using var command = CreateCommand(connection, target, tenants, now, byTenant: true);
                await using var reader = await command.ExecuteReaderAsync(token).ConfigureAwait(false);
                while (await reader.ReadAsync(token).ConfigureAwait(false))
                    entries.Add(reader.GetInt32(0), ReadEntry(reader, target, now));
                foreach (var tenant in tenants)
                    results.Add((tenant, entries.TryGetValue(tenant, out var entry) ? entry : Empty(target)));
            }
            return results;
        }, ct).ConfigureAwait(false);

        return measured ?? [.. tenants.SelectMany(tenant => targets.Select(target => (tenant, Empty(target))))];
    }

    private async Task<IReadOnlyList<OutboxBacklogEntry>> MeasureAllAsync(
        IReadOnlyCollection<OutboxBacklogTarget> targets,
        int[] tenantIds,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        List<OutboxBacklogEntry> entries = new(targets.Count);

        // One connection for every group of the refresh: the groups differ only in their two window
        // parameters, and re-opening per group would add a round trip each for no benefit.
        await using NpgsqlConnection connection = await dataSource
            .OpenDbConnectionAsync(cancellationToken)
            .ConfigureAwait(false);

        foreach (OutboxBacklogTarget target in targets)
        {
            entries.Add(await MeasureAsync(connection, target, tenantIds, now, cancellationToken).ConfigureAwait(false));
        }

        return entries;
    }

    private async Task<OutboxBacklogEntry> MeasureAsync(
        NpgsqlConnection connection,
        OutboxBacklogTarget target,
        int[] tenantIds,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        await using var command = CreateCommand(connection, target, tenantIds, now, byTenant: false);
        await using NpgsqlDataReader reader = await command
            .ExecuteReaderAsync(cancellationToken)
            .ConfigureAwait(false);

        // A group with nothing rentable returns no row at all; reporting it as zero keeps the
        // series present, so "queue is empty" and "provider cannot tell" stay distinguishable.
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            return Empty(target);

        return ReadEntry(reader, target, now);
    }

    private NpgsqlCommand CreateCommand(NpgsqlConnection connection, OutboxBacklogTarget target,
        int[] tenantIds, DateTimeOffset now, bool byTenant)
    {
        // Same window arithmetic as FilterFactory.CreateFilter: the rent query looks back from
        // the start of the day, and a task becomes rentable only after `now - BatchingWindow`.
        // The configured age limit can only narrow that window, never widen it.
        DateTimeOffset windowFrom = now.StartOfDay() - target.LookbackInterval;

        // Replays bypass the rental lookback, but the explicit measurement cap applies to all tasks.
        long backlogFrom = _maxTaskAge is { } age ? (now - age).ToUnixTimeSeconds() : long.MinValue;
        var command = new NpgsqlCommand { Connection = connection };
        if (Routes.TryGetValue(target.ConsumerGroup, out var route))
        {
            command.CommandText = byTenant ? sql.SqlRoutedBacklogByTenant : sql.SqlRoutedBacklog;
            command.Parameters.AddWithValue("parts", route.Parts);
            command.Parameters.AddWithValue("types", route.Types);
        }
        else
        {
            // Direct probe callers may query a group without a local subscription.
            command.CommandText = byTenant ? sql.SqlTrackBacklogByTenant : sql.SqlTrackBacklog;
        }
        command.Parameters.AddWithValue(SqlParam.BacklogFrom, backlogFrom);
        command
            .AddParamTenantIds(tenantIds)
            .AddParamConsumerGroupId(target.ConsumerGroup)
            .AddParamWindowFrom(windowFrom)
            .AddParamRetryAfter(now - target.BatchingWindow);

        return command;
    }

    private static OutboxBacklogEntry ReadEntry(NpgsqlDataReader reader, OutboxBacklogTarget target, DateTimeOffset now)
    {
        long nowSeconds = now.ToUnixTimeSeconds();
        long ready = reader.GetInt64(1);
        long oldest = reader.IsDBNull(2) ? nowSeconds : reader.GetInt64(2);

        return new OutboxBacklogEntry(
            target.ConsumerGroup,
            ready,
            TimeSpan.FromSeconds(Math.Max(0, nowSeconds - oldest)));
    }

    /// <summary>One zero entry per requested group: "this group has nothing to rent right now".</summary>
    /// <remarks>
    /// Used when there is nothing to measure at all — no tenant of the provider is known, or the task
    /// table has not been created yet. Returning the groups instead of an empty list keeps the gauge
    /// series present, which is what separates "empty queue" from "this provider cannot tell".
    /// </remarks>
    private static OutboxBacklogEntry[] Zeroes(IReadOnlyCollection<OutboxBacklogTarget> targets)
    {
        OutboxBacklogEntry[] entries = new OutboxBacklogEntry[targets.Count];
        int index = 0;

        foreach (OutboxBacklogTarget target in targets)
        {
            entries[index++] = Empty(target);
        }

        return entries;
    }

    /// <summary>The "nothing to rent" answer for one group.</summary>
    private static OutboxBacklogEntry Empty(OutboxBacklogTarget target)
        => new(target.ConsumerGroup, 0, TimeSpan.Zero);

    private async ValueTask<int[]> GetTenantIdsAsync(CancellationToken cancellationToken)
    {
        if (DetectTenantsFromMessages)
        {
            return [.. await dataSource.ExecuteReaderListAsync(sql.SqlSelectTenantForMetrics,
                static reader => reader.GetInt32(0), cancellationToken).ConfigureAwait(false)];
        }
        if (partitionalSupport is null) return [];

        return await partitionalSupport
            .GetTenantIdsAsync(cancellationToken)
            .ConfigureAwait(false);
    }
}
