using Npgsql;
using Sa.Data.PostgreSql;
using Sa.Outbox.PostgreSql.Services;
using Sa.Outbox.PostgreSql.SqlBuilder;

namespace Sa.Outbox.PostgreSql.Tracking;

/// <summary>
/// The PostgreSQL implementation of <see cref="IPgOutboxMessageMaintenance"/>: inserts successor tasks
/// so the delivery pipeline picks them up again.
/// </summary>
internal sealed class PgOutboxMessageMaintenance(
    IPgDataSource dataSource,
    SqlOutboxBuilder sql,
    PgOutboxStorageTablesProbe storage,
    IOutboxPartRepository partitions,
    TimeProvider? timeProvider = null) : IPgOutboxMessageMaintenance
{
    private readonly TimeProvider _timeProvider = timeProvider ?? TimeProvider.System;

    public ValueTask<int> ExpireMissingAsync(int tenantId, string consumerGroup, int limit, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(consumerGroup);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(limit);
        return ExpireCoreAsync(tenantId, consumerGroup, limit, cancellationToken);
    }

    private async ValueTask<int> ExpireCoreAsync(int tenantId, string group, int limit, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!await storage.ExistsAsync(PgOutboxStorageTable.Task, ct).ConfigureAwait(false)) return 0;
        var now = _timeProvider.GetUtcNow();
        await partitions.EnsureDeliveryPartsAsync([new OutboxPartInfo(tenantId, group, now)], ct).ConfigureAwait(false);
        await using var db = await dataSource.OpenDbConnectionAsync(ct).ConfigureAwait(false);
        await using var cmd = new NpgsqlCommand(sql.SqlExpireMissing, db);
        cmd.Parameters.AddWithValue(SqlParam.TenantId, tenantId);
        cmd.Parameters.AddWithValue(SqlParam.ConsumerGroupId, group);
        cmd.Parameters.AddWithValue(SqlParam.CreatedAt, now.ToUnixTimeSeconds());
        cmd.Parameters.AddWithValue(SqlParam.Limit, limit);
        cmd.Parameters.AddWithValue(SqlParam.TransactId, Guid.NewGuid().ToString("N"));
        cmd.Parameters.AddWithValue(SqlParam.StatusMessage, "MessageExpired");
        return await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    public async ValueTask<PgRequeueResult> RequeueAsync(
        string payloadId,
        int tenantId,
        string? consumerGroup = null,
        string? part = null,
        DateTimeOffset? fromDate = null,
        DateTimeOffset? toDate = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(payloadId);
        if (consumerGroup is not null) ArgumentException.ThrowIfNullOrWhiteSpace(consumerGroup);
        if (part is not null) ArgumentException.ThrowIfNullOrWhiteSpace(part);

        (DateTimeOffset windowFrom, DateTimeOffset windowTo) =
            TrackingWindow.Resolve(_timeProvider, fromDate, toDate);

        return await ExecuteAsync(tenantId,
            sql.SqlRequeueByPayload,
            command =>
            {
                AddCommon(command, tenantId, windowFrom, windowTo);
                command.Parameters.Add(new NpgsqlParameter<string>(SqlParam.PayloadId, payloadId));
                TrackingParameters.AddOptionalText(command, SqlParam.ConsumerGroupId, consumerGroup);
                TrackingParameters.AddOptionalText(command, SqlParam.MsgPart, part);
            },
            cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask<PgRequeueResult> RequeueBySequenceAsync(
        long msgSeq,
        int tenantId,
        string? consumerGroup = null,
        DateTimeOffset? fromDate = null,
        DateTimeOffset? toDate = null,
        CancellationToken cancellationToken = default)
    {
        if (consumerGroup is not null) ArgumentException.ThrowIfNullOrWhiteSpace(consumerGroup);

        (DateTimeOffset windowFrom, DateTimeOffset windowTo) =
            TrackingWindow.Resolve(_timeProvider, fromDate, toDate);

        return await ExecuteAsync(tenantId,
            sql.SqlRequeueBySequence,
            command =>
            {
                AddCommon(command, tenantId, windowFrom, windowTo);
                command.Parameters.Add(new NpgsqlParameter<long>(SqlParam.MsgSeq, msgSeq));
                TrackingParameters.AddOptionalText(command, SqlParam.ConsumerGroupId, consumerGroup);

                // The template also carries the optional part filter; bind it as NULL. A sequence is
                // unique across parts, so the filter would only add a predicate.
                TrackingParameters.AddOptionalText(command, SqlParam.MsgPart, null);
            },
            cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask<PgRequeueResult> RequeueTaskAsync(
        long taskId,
        int tenantId,
        DateTimeOffset? fromDate = null,
        DateTimeOffset? toDate = null,
        CancellationToken cancellationToken = default)
    {
        (DateTimeOffset windowFrom, DateTimeOffset windowTo) =
            TrackingWindow.Resolve(_timeProvider, fromDate, toDate);

        return await ExecuteAsync(tenantId,
            sql.SqlRequeueByTaskId,
            command =>
            {
                AddCommon(command, tenantId, windowFrom, windowTo);
                command.Parameters.Add(new NpgsqlParameter<long>(SqlParam.TaskId, taskId));

                // The task id is unique and the group is implied by the row; the template's optional
                // filters are bound as NULL.
                TrackingParameters.AddOptionalText(command, SqlParam.ConsumerGroupId, null);
                TrackingParameters.AddOptionalText(command, SqlParam.MsgPart, null);
            },
            cancellationToken).ConfigureAwait(false);
    }

    private static void AddCommon(
        NpgsqlCommand command,
        int tenantId,
        DateTimeOffset windowFrom,
        DateTimeOffset windowTo)
    {
        command.Parameters.Add(new NpgsqlParameter<int>(SqlParam.TenantId, tenantId));
        command.Parameters.Add(new NpgsqlParameter<long>(SqlParam.WindowFrom, TrackingWindow.CeilingSecond(windowFrom)));
        command.Parameters.Add(new NpgsqlParameter<long>(SqlParam.WindowTo, windowTo.ToUnixTimeSeconds()));
    }

    private async Task<List<string>> ResolveGroupsAsync(SqlOutboxBuilder.RequeueTemplate query, Action<NpgsqlCommand> bind, CancellationToken ct)
    {
        await using var db = await dataSource.OpenDbConnectionAsync(ct).ConfigureAwait(false);
        await using var command = new NpgsqlCommand(query.Groups, db);
        bind(command);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        var groups = new List<string>();
        while (await reader.ReadAsync(ct).ConfigureAwait(false)) groups.Add(reader.GetString(0));
        return groups;
    }

    private async ValueTask<PgRequeueResult> ExecuteAsync(
        int tenantId,
        SqlOutboxBuilder.RequeueTemplate query,
        Action<NpgsqlCommand> bind,
        CancellationToken cancellationToken)
    {
        // No task table means no group has ever loaded anything: there is nothing to requeue.
        // The probe remembers a "yes" for the life of the process, so a warm deployment skips
        // the catalog entirely.
        return await storage.ReadAsync(async token =>
        {
            if (!await storage.ExistsAsync(PgOutboxStorageTable.Task, token).ConfigureAwait(false))
            {
                return default(PgRequeueResult);
            }

            var now = _timeProvider.GetUtcNow();
            var groups = await ResolveGroupsAsync(query, bind, token).ConfigureAwait(false);
            if (groups.Count == 0) return default(PgRequeueResult);
            // A group can settle during partition preparation. The INSERT creates no
            // successors if its snapshot needs more groups, so retrying cannot duplicate work.
            var pending = groups.ToArray();
            while (true)
            {
                await partitions.EnsureTaskPartsAsync(pending.Select(g => new OutboxPartInfo(tenantId, g, now)), token).ConfigureAwait(false);
                await using NpgsqlConnection connection = await dataSource
                    .OpenDbConnectionAsync(token)
                    .ConfigureAwait(false);

                await using var command = new NpgsqlCommand(query.Insert, connection);
                bind(command);

                command.Parameters.AddWithValue("prepared", groups.ToArray());
                command.Parameters.AddWithValue(SqlParam.NowDate, now.ToUnixTimeSeconds());
                await using var reader = await command.ExecuteReaderAsync(token).ConfigureAwait(false);
                // The first result is the shared transaction lock. The INSERT uses a fresh snapshot after it.
                await reader.NextResultAsync(token).ConfigureAwait(false);
                await reader.ReadAsync(token).ConfigureAwait(false);
                pending = reader.GetFieldValue<string[]>(2);
                if (pending.Length == 0) return new PgRequeueResult(reader.GetInt32(0), reader.GetInt32(1));
                groups.AddRange(pending);
            }
        }, cancellationToken).ConfigureAwait(false);
    }
}
