using Npgsql;
using NpgsqlTypes;
using Sa.Data.PostgreSql;
using Sa.Extensions;
using Sa.Outbox.Delivery;
using Sa.Outbox.PostgreSql.SqlBuilder;

namespace Sa.Outbox.PostgreSql.Tracking;

/// <summary>
/// The PostgreSQL implementation of <see cref="IPgOutboxMessageTracker"/>: read-only queries over the
/// provider's own tables.
/// </summary>
/// <remarks>
/// <para>
/// The projection order in <see cref="SqlOutboxBuilder"/> is the reading contract — the reader binds
/// by ordinal, so the two must change together. Aliases only make the SQL self-documenting (and avoid
/// ambiguous duplicate column names in a self-join).
/// </para>
/// <para>
/// Nothing here retries a transient failure. These are diagnostic reads: the caller decides whether a
/// transient failure is worth repeating, and the provider's <c>PgRetryStrategy</c> exists for the
/// delivery path, which must not lose a batch. The one retry that does exist is inside
/// <see cref="PgOutboxStorageTablesProbe.ReadAsync{T}"/> and re-runs a read whose table set turned
/// out to be stale — it never repeats a statement that failed for any other reason.
/// </para>
/// </remarks>
internal sealed class PgOutboxMessageTracker(
    IPgDataSource dataSource,
    SqlOutboxBuilder sql,
    PgOutboxStorageTablesProbe storage,
    TimeProvider? timeProvider = null) : IPgOutboxMessageTracker
{
    private readonly TimeProvider _timeProvider = timeProvider ?? TimeProvider.System;

    public async ValueTask<IReadOnlyList<PgOutboxMessageTrace>> GetAsync(
        string payloadId,
        int tenantId,
        string? part = null,
        DateTimeOffset? fromDate = null,
        DateTimeOffset? toDate = null,
        CancellationToken cancellationToken = default)
    {
        // An empty payload id is what the provider stores for a message without one; matching every
        // such message is never what the caller meant.
        ArgumentException.ThrowIfNullOrWhiteSpace(payloadId);
        if (part is not null) ArgumentException.ThrowIfNullOrWhiteSpace(part);

        (DateTimeOffset windowFrom, DateTimeOffset windowTo) = TrackingWindow.Resolve(_timeProvider, fromDate, toDate);

        return await storage.ReadAsync<IReadOnlyList<PgOutboxMessageTrace>>(async token =>
        {
            if (!await storage.ExistsAsync(PgOutboxStorageTable.Message, token).ConfigureAwait(false))
            {
                return [];
            }

            bool hasTask = await storage.ExistsAsync(PgOutboxStorageTable.Task, token).ConfigureAwait(false);

            string query = (part is null, hasTask) switch
            {
                (true, true) => sql.SqlTrackMessagesByPayload,
                (false, true) => sql.SqlTrackMessagesByPayloadAndPart,
                (true, false) => sql.SqlTrackMessagesByPayloadNoTask,
                (false, false) => sql.SqlTrackMessagesByPayloadAndPartNoTask,
            };

            List<TraceRow> rows = await ReadTracesAsync(
                query,
                command =>
                {
                    command.Parameters.Add(new NpgsqlParameter<int>(SqlParam.TenantId, tenantId));
                    command.Parameters.Add(new NpgsqlParameter<string>(SqlParam.PayloadId, payloadId));
                    command.Parameters.Add(new NpgsqlParameter<long>(SqlParam.WindowFrom, windowFrom.ToUnixTimeSeconds()));
                    command.Parameters.Add(new NpgsqlParameter<long>(SqlParam.WindowTo, windowTo.ToUnixTimeSeconds()));

                    if (part is not null)
                        command.Parameters.Add(new NpgsqlParameter<string>(SqlParam.MsgPart, part));
                },
                token).ConfigureAwait(false);

            return await ToTracesAsync(rows, windowFrom, windowTo, token).ConfigureAwait(false);
        }, cancellationToken).ConfigureAwait(false);
    }

    public ValueTask<IReadOnlyList<PgOutboxMessageTrace>> GetManyAsync(
        IReadOnlyCollection<string> payloadIds,
        int tenantId,
        string? part = null,
        DateTimeOffset? fromDate = null,
        DateTimeOffset? toDate = null,
        CancellationToken cancellationToken = default)
    {
        // Validation stays on the non-async path so a bad argument reaches the caller as a
        // synchronous throw instead of being captured in the returned task.
        ArgumentNullException.ThrowIfNull(payloadIds);
        if (part is not null) ArgumentException.ThrowIfNullOrWhiteSpace(part);

        // Blank ids are what the provider stores for a message without one; matching them would pull
        // in unrelated messages. Duplicates would only repeat the same predicate value.
        string[] ids =
        [
            .. payloadIds
                .Where(id => !string.IsNullOrWhiteSpace(id))
                .Distinct(StringComparer.Ordinal),
        ];

        if (ids.Length == 0) return ValueTask.FromResult<IReadOnlyList<PgOutboxMessageTrace>>([]);

        return GetManyCoreAsync(ids, tenantId, part, fromDate, toDate, cancellationToken);
    }

    private async ValueTask<IReadOnlyList<PgOutboxMessageTrace>> GetManyCoreAsync(
        string[] ids,
        int tenantId,
        string? part,
        DateTimeOffset? fromDate,
        DateTimeOffset? toDate,
        CancellationToken cancellationToken)
    {
        (DateTimeOffset windowFrom, DateTimeOffset windowTo) =
            TrackingWindow.Resolve(_timeProvider, fromDate, toDate);

        return await storage.ReadAsync<IReadOnlyList<PgOutboxMessageTrace>>(async token =>
        {
            if (!await storage.ExistsAsync(PgOutboxStorageTable.Message, token).ConfigureAwait(false))
            {
                return [];
            }

            bool hasTask = await storage.ExistsAsync(PgOutboxStorageTable.Task, token).ConfigureAwait(false);

            string query = (part is null, hasTask) switch
            {
                (true, true) => sql.SqlTrackMessagesByPayloads,
                (false, true) => sql.SqlTrackMessagesByPayloadsAndPart,
                (true, false) => sql.SqlTrackMessagesByPayloadsNoTask,
                (false, false) => sql.SqlTrackMessagesByPayloadsAndPartNoTask,
            };

            List<TraceRow> rows = await ReadTracesAsync(
                query,
                command =>
                {
                    command.Parameters.Add(new NpgsqlParameter<int>(SqlParam.TenantId, tenantId));
                    command.Parameters.Add(new NpgsqlParameter<string[]>(SqlParam.PayloadIds, ids));
                    command.Parameters.Add(new NpgsqlParameter<long>(SqlParam.WindowFrom, windowFrom.ToUnixTimeSeconds()));
                    command.Parameters.Add(new NpgsqlParameter<long>(SqlParam.WindowTo, windowTo.ToUnixTimeSeconds()));

                    if (part is not null)
                        command.Parameters.Add(new NpgsqlParameter<string>(SqlParam.MsgPart, part));
                },
                token).ConfigureAwait(false);

            return await ToTracesAsync(rows, windowFrom, windowTo, token).ConfigureAwait(false);
        }, cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask<PgOutboxMessageTrace?> GetBySequenceAsync(
        long msgSeq,
        int tenantId,
        DateTimeOffset? fromDate = null,
        DateTimeOffset? toDate = null,
        CancellationToken cancellationToken = default)
    {
        (DateTimeOffset windowFrom, DateTimeOffset windowTo) = TrackingWindow.Resolve(_timeProvider, fromDate, toDate);

        return await storage.ReadAsync<PgOutboxMessageTrace?>(async token =>
        {
            if (!await storage.ExistsAsync(PgOutboxStorageTable.Message, token).ConfigureAwait(false))
            {
                return null;
            }

            bool hasTask = await storage.ExistsAsync(PgOutboxStorageTable.Task, token).ConfigureAwait(false);

            List<TraceRow> rows = await ReadTracesAsync(
                hasTask ? sql.SqlTrackMessageBySequence : sql.SqlTrackMessageBySequenceNoTask,
                command =>
                {
                    command.Parameters.Add(new NpgsqlParameter<int>(SqlParam.TenantId, tenantId));
                    command.Parameters.Add(new NpgsqlParameter<long>(SqlParam.MsgSeq, msgSeq));
                    command.Parameters.Add(new NpgsqlParameter<long>(SqlParam.WindowFrom, windowFrom.ToUnixTimeSeconds()));
                    command.Parameters.Add(new NpgsqlParameter<long>(SqlParam.WindowTo, windowTo.ToUnixTimeSeconds()));
                },
                token).ConfigureAwait(false);

            IReadOnlyList<PgOutboxMessageTrace> traces =
                await ToTracesAsync(rows, windowFrom, windowTo, token).ConfigureAwait(false);

            return traces.Count == 0 ? null : traces[0];
        }, cancellationToken).ConfigureAwait(false);
    }

    public ValueTask<IReadOnlyList<PgOutboxMessageTrace>> GetByTraceIdAsync(
        Guid traceId,
        int tenantId,
        DateTimeOffset? fromDate = null,
        DateTimeOffset? toDate = null,
        CancellationToken cancellationToken = default)
    {
        // Guid.Empty is the "no trace id" value a pre-upgrade row carries; matching it would return
        // every such message instead of the one the caller meant.
        if (traceId == Guid.Empty)
        {
            throw new ArgumentException("The trace id must not be empty.", nameof(traceId));
        }

        return GetByTraceIdCoreAsync(traceId, tenantId, fromDate, toDate, cancellationToken);
    }

    private async ValueTask<IReadOnlyList<PgOutboxMessageTrace>> GetByTraceIdCoreAsync(
        Guid traceId,
        int tenantId,
        DateTimeOffset? fromDate,
        DateTimeOffset? toDate,
        CancellationToken cancellationToken)
    {
        (DateTimeOffset windowFrom, DateTimeOffset windowTo) = TrackingWindow.Resolve(_timeProvider, fromDate, toDate);

        return await storage.ReadAsync<IReadOnlyList<PgOutboxMessageTrace>>(async token =>
        {
            if (!await storage.ExistsAsync(PgOutboxStorageTable.Message, token).ConfigureAwait(false))
            {
                return [];
            }

            bool hasTask = await storage.ExistsAsync(PgOutboxStorageTable.Task, token).ConfigureAwait(false);

            List<TraceRow> rows = await ReadTracesAsync(
                hasTask ? sql.SqlTrackMessagesByTraceId : sql.SqlTrackMessagesByTraceIdNoTask,
                command =>
                {
                    command.Parameters.Add(new NpgsqlParameter<int>(SqlParam.TenantId, tenantId));
                    command.Parameters.Add(new NpgsqlParameter<Guid>(SqlParam.TraceId, traceId));
                    command.Parameters.Add(new NpgsqlParameter<long>(SqlParam.WindowFrom, windowFrom.ToUnixTimeSeconds()));
                    command.Parameters.Add(new NpgsqlParameter<long>(SqlParam.WindowTo, windowTo.ToUnixTimeSeconds()));
                },
                token).ConfigureAwait(false);

            return await ToTracesAsync(rows, windowFrom, windowTo, token).ConfigureAwait(false);
        }, cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask<IReadOnlyList<PgOutboxConsumerGroup>> GetConsumerGroupsAsync(
        int tenantId,
        CancellationToken cancellationToken = default)
    {
        return await storage.ReadAsync<IReadOnlyList<PgOutboxConsumerGroup>>(async token =>
        {
            if (!await storage.ExistsAsync(PgOutboxStorageTable.Offset, token).ConfigureAwait(false))
            {
                return [];
            }

            await using NpgsqlConnection connection = await dataSource
                .OpenDbConnectionAsync(token)
                .ConfigureAwait(false);

            await using var command = new NpgsqlCommand(sql.SqlTrackConsumerGroups, connection);
            command.Parameters.Add(new NpgsqlParameter<int>(SqlParam.TenantId, tenantId));

            List<PgOutboxConsumerGroup> groups = [];

            await using NpgsqlDataReader reader = await command
                .ExecuteReaderAsync(token)
                .ConfigureAwait(false);

            while (await reader.ReadAsync(token).ConfigureAwait(false))
            {
                groups.Add(new PgOutboxConsumerGroup
                {
                    // The column is nullable in the DDL, although it is half of the primary key.
                    ConsumerGroup = reader.IsDBNull(0) ? string.Empty : reader.GetString(0),
                    TenantId = reader.GetInt32(1),
                    OffsetSeq = reader.GetInt64(2),
                    UpdatedAt = reader.IsDBNull(3) ? null : reader.GetFieldValue<DateTimeOffset>(3),
                });
            }

            return groups;
        }, cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask<IReadOnlyList<PgOutboxStatusCount>> CountAsync(
        int tenantId,
        string? consumerGroup = null,
        string? part = null,
        DateTimeOffset? fromDate = null,
        DateTimeOffset? toDate = null,
        CancellationToken cancellationToken = default)
    {
        if (consumerGroup is not null) ArgumentException.ThrowIfNullOrWhiteSpace(consumerGroup);
        if (part is not null) ArgumentException.ThrowIfNullOrWhiteSpace(part);

        (DateTimeOffset windowFrom, DateTimeOffset windowTo) =
            TrackingWindow.Resolve(_timeProvider, fromDate, toDate);

        return await storage.ReadAsync<IReadOnlyList<PgOutboxStatusCount>>(async token =>
        {
            if (!await storage.ExistsAsync(PgOutboxStorageTable.Task, token).ConfigureAwait(false))
            {
                return [];
            }

            await using NpgsqlConnection connection = await dataSource
                .OpenDbConnectionAsync(token)
                .ConfigureAwait(false);

            await using var command = new NpgsqlCommand(sql.SqlTrackCounts, connection);
            command.Parameters.Add(new NpgsqlParameter<int>(SqlParam.TenantId, tenantId));
            command.Parameters.Add(new NpgsqlParameter<long>(SqlParam.WindowFrom, windowFrom.ToUnixTimeSeconds()));
            command.Parameters.Add(new NpgsqlParameter<long>(SqlParam.WindowTo, windowTo.ToUnixTimeSeconds()));
            command.Parameters.Add(new NpgsqlParameter<long>(
                SqlParam.NowDate,
                _timeProvider.GetUtcNow().ToUnixTimeSeconds()));
            TrackingParameters.AddOptionalText(command, SqlParam.ConsumerGroupId, consumerGroup);
            TrackingParameters.AddOptionalText(command, SqlParam.MsgPart, part);

            List<PgOutboxStatusCount> counts = [];

            await using NpgsqlDataReader reader = await command
                .ExecuteReaderAsync(token)
                .ConfigureAwait(false);

            while (await reader.ReadAsync(token).ConfigureAwait(false))
            {
                counts.Add(new PgOutboxStatusCount
                {
                    ConsumerGroup = reader.GetString(0),
                    StatusCode = (DeliveryStatusCode)reader.GetInt32(1),
                    Count = reader.GetInt64(2),
                    Stuck = reader.GetInt64(3),
                });
            }

            return counts;
        }, cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask<PgOutboxMessagePayload?> GetPayloadAsync(
        long msgSeq,
        int tenantId,
        DateTimeOffset? fromDate = null,
        DateTimeOffset? toDate = null,
        CancellationToken cancellationToken = default)
    {
        (DateTimeOffset windowFrom, DateTimeOffset windowTo) =
            TrackingWindow.Resolve(_timeProvider, fromDate, toDate);

        return await storage.ReadAsync<PgOutboxMessagePayload?>(async token =>
        {
            if (!await storage.ExistsAsync(PgOutboxStorageTable.Message, token).ConfigureAwait(false))
            {
                return null;
            }

            bool hasType = await storage.ExistsAsync(PgOutboxStorageTable.Type, token).ConfigureAwait(false);

            await using NpgsqlConnection connection = await dataSource
                .OpenDbConnectionAsync(token)
                .ConfigureAwait(false);

            await using var command = new NpgsqlCommand(
                hasType ? sql.SqlTrackPayload : sql.SqlTrackPayloadNoType,
                connection);

            command.Parameters.Add(new NpgsqlParameter<int>(SqlParam.TenantId, tenantId));
            command.Parameters.Add(new NpgsqlParameter<long>(SqlParam.MsgSeq, msgSeq));
            command.Parameters.Add(new NpgsqlParameter<long>(SqlParam.WindowFrom, windowFrom.ToUnixTimeSeconds()));
            command.Parameters.Add(new NpgsqlParameter<long>(SqlParam.WindowTo, windowTo.ToUnixTimeSeconds()));

            await using NpgsqlDataReader reader = await command
                .ExecuteReaderAsync(token)
                .ConfigureAwait(false);

            if (!await reader.ReadAsync(token).ConfigureAwait(false)) return null;

            return new PgOutboxMessagePayload
            {
                MsgSeq = reader.GetInt64(0),
                PayloadTypeId = reader.GetInt64(1),
                PayloadType = reader.IsDBNull(2) ? null : reader.GetString(2),
                Size = reader.GetInt32(3),
                Payload = reader.IsDBNull(4)
                    ? ReadOnlyMemory<byte>.Empty
                    : new ReadOnlyMemory<byte>(reader.GetFieldValue<byte[]>(4)),
            };
        }, cancellationToken).ConfigureAwait(false);
    }

    public ValueTask<IReadOnlyList<PgOutboxTaskEntry>> SearchAsync(
        PgOutboxTaskQuery query,
        CancellationToken cancellationToken = default)
    {
        // Validation stays on the non-async path so a bad argument reaches the caller as a
        // synchronous throw instead of being captured in the returned task.
        ArgumentNullException.ThrowIfNull(query);
        if (query.Part is not null) ArgumentException.ThrowIfNullOrWhiteSpace(query.Part);
        if (query.ConsumerGroup is not null) ArgumentException.ThrowIfNullOrWhiteSpace(query.ConsumerGroup);

        // Guid.Empty is the "no trace id" value a pre-upgrade row carries; matching it would return
        // every legacy task instead of the trace the caller meant.
        if (query.TraceId == Guid.Empty)
        {
            throw new ArgumentException("query.TraceId must not be empty.", nameof(query));
        }

        if (query.Limit is < 1 or > PgOutboxTaskQuery.MaxLimit)
        {
            throw new ArgumentOutOfRangeException(
                nameof(query),
                query.Limit,
                $"query.Limit must be between 1 and {PgOutboxTaskQuery.MaxLimit}.");
        }

        // An empty status set must match nothing, not everything: it can only be a caller mistake, and
        // silently dropping the filter would return the whole queue instead.
        int[]? statuses = query.Statuses is null
            ? null
            : [.. query.Statuses.Select(s => (int)s).Distinct()];

        // The trace filter is the only one that lives on the message table; keep the task-only query
        // for every other search instead of paying for a join on the dashboard path.
        string searchSql = query.TraceId is null ? sql.SqlTrackSearch : sql.SqlTrackSearchByTrace;

        return SearchCoreAsync(query, statuses, searchSql, cancellationToken);
    }

    private async ValueTask<IReadOnlyList<PgOutboxTaskEntry>> SearchCoreAsync(
        PgOutboxTaskQuery query,
        int[]? statuses,
        string searchSql,
        CancellationToken cancellationToken)
    {
        (DateTimeOffset windowFrom, DateTimeOffset windowTo) =
            TrackingWindow.Resolve(_timeProvider, query.FromDate, query.ToDate);

        long nowUnix = _timeProvider.GetUtcNow().ToUnixTimeSeconds();

        return await storage.ReadAsync<IReadOnlyList<PgOutboxTaskEntry>>(async token =>
        {
            if (!await storage.ExistsAsync(PgOutboxStorageTable.Task, token).ConfigureAwait(false))
            {
                return [];
            }

            await using NpgsqlConnection connection = await dataSource
                .OpenDbConnectionAsync(token)
                .ConfigureAwait(false);

            await using var command = new NpgsqlCommand(searchSql, connection);
            BindSearchParameters(command, query, statuses, windowFrom, windowTo);

            List<PgOutboxTaskEntry> entries = [];

            await using NpgsqlDataReader reader = await command
                .ExecuteReaderAsync(token)
                .ConfigureAwait(false);

            while (await reader.ReadAsync(token).ConfigureAwait(false))
            {
                entries.Add(ReadTaskEntry(reader, query.TenantId, nowUnix));
            }

            return entries;
        }, cancellationToken).ConfigureAwait(false);
    }

    private static void BindSearchParameters(
        NpgsqlCommand command,
        PgOutboxTaskQuery query,
        int[]? statuses,
        DateTimeOffset windowFrom,
        DateTimeOffset windowTo)
    {
        command.Parameters.Add(new NpgsqlParameter<int>(SqlParam.TenantId, query.TenantId));
        command.Parameters.Add(new NpgsqlParameter<long>(SqlParam.WindowFrom, windowFrom.ToUnixTimeSeconds()));
        command.Parameters.Add(new NpgsqlParameter<long>(SqlParam.WindowTo, windowTo.ToUnixTimeSeconds()));
        command.Parameters.Add(new NpgsqlParameter<int>(SqlParam.Limit, query.Limit));

        TrackingParameters.AddOptionalText(command, SqlParam.ConsumerGroupId, query.ConsumerGroup);
        TrackingParameters.AddOptionalText(command, SqlParam.MsgPart, query.Part);

        if (query.TraceId is Guid traceId)
        {
            command.Parameters.Add(new NpgsqlParameter<Guid>(SqlParam.TraceId, traceId));
        }

        command.Parameters.Add(new NpgsqlParameter(SqlParam.Statuses, NpgsqlDbType.Array | NpgsqlDbType.Integer)
        {
            Value = statuses ?? (object)DBNull.Value,
        });

        // Typed nullable longs: the statement guards the cursor comparison with `@cur_seq IS NULL`,
        // and an untyped null cannot be bound to a bigint comparison.
        command.Parameters.Add(new NpgsqlParameter<long?>(SqlParam.CursorSeq, query.After?.MsgSeq));
        command.Parameters.Add(new NpgsqlParameter<long?>(SqlParam.CursorTask, query.After?.TaskId));
    }

    private static PgOutboxTaskEntry ReadTaskEntry(NpgsqlDataReader reader, int tenantId, long nowUnix)
    {
        var status = (DeliveryStatusCode)reader.GetInt32(7);
        long lockExpiresOn = reader.IsDBNull(11) ? 0 : reader.GetInt64(11);
        long errorId = reader.IsDBNull(12) ? 0 : reader.GetInt64(12);

        return new PgOutboxTaskEntry
        {
            TaskId = reader.GetInt64(0),
            ParentTaskId = reader.IsDBNull(13) ? null : reader.GetInt64(13),
            ConsumerGroup = reader.GetString(1),
            MsgSeq = reader.GetInt64(2),
            PayloadId = reader.GetString(3),
            TenantId = tenantId,
            Part = reader.GetString(4),
            MessageCreatedAt = reader.GetInt64(5).ToDateTimeOffsetFromUnixTimestamp(),
            TaskCreatedAt = reader.GetInt64(6).ToDateTimeOffsetFromUnixTimestamp(),
            StatusCode = status,
            StatusMessage = reader.GetString(8),
            Attempt = reader.GetInt32(9),
            DeliveredAt = ReadOptionalTimestamp(reader, 10),
            LockExpiresOn = lockExpiresOn > 0
                ? lockExpiresOn.ToDateTimeOffsetFromUnixTimestamp()
                : null,
            ErrorId = errorId > 0 ? errorId : null,
            IsStuck = status == DeliveryStatusCode.Processing && lockExpiresOn < nowUnix,
        };
    }

    public ValueTask<IReadOnlyList<PgOutboxDeliveryAttempt>> GetHistoryAsync(
        string payloadId,
        int tenantId,
        string? consumerGroup = null,
        DateTimeOffset? fromDate = null,
        DateTimeOffset? toDate = null,
        int limit = 500,
        CancellationToken cancellationToken = default)
    {
        // Validation stays on the non-async path so a bad argument reaches the caller as a
        // synchronous throw instead of being captured in the returned task.
        ArgumentException.ThrowIfNullOrWhiteSpace(payloadId);
        if (consumerGroup is not null) ArgumentException.ThrowIfNullOrWhiteSpace(consumerGroup);

        // Capped like every other read: the LIMIT is bound as a parameter, so an over-sized page is
        // rejected before the statement is sent rather than after the rows have been allocated.
        if (limit is < 1 or > TrackingLimits.MaxRows)
        {
            throw new ArgumentOutOfRangeException(
                nameof(limit),
                limit,
                $"limit must be between 1 and {TrackingLimits.MaxRows}.");
        }

        return GetHistoryCoreAsync(payloadId, tenantId, consumerGroup, fromDate, toDate, limit, cancellationToken);
    }

    private async ValueTask<IReadOnlyList<PgOutboxDeliveryAttempt>> GetHistoryCoreAsync(
        string payloadId,
        int tenantId,
        string? consumerGroup,
        DateTimeOffset? fromDate,
        DateTimeOffset? toDate,
        int limit,
        CancellationToken cancellationToken)
    {
        (DateTimeOffset windowFrom, DateTimeOffset windowTo) = TrackingWindow.Resolve(_timeProvider, fromDate, toDate);

        return await storage.ReadAsync<IReadOnlyList<PgOutboxDeliveryAttempt>>(async token =>
        {
            if (!await storage.ExistsAsync(PgOutboxStorageTable.Delivery, token).ConfigureAwait(false))
            {
                return [];
            }

            await using NpgsqlConnection connection = await dataSource
                .OpenDbConnectionAsync(token)
                .ConfigureAwait(false);

            // Read the history rows in a nested scope: its command and reader must be disposed
            // before the same connection is used to resolve __error$ rows. Npgsql allows only one
            // command in progress per connection.
            List<AttemptRow> rows = await ReadHistoryRowsAsync(
                connection,
                new HistoryRead(payloadId, tenantId, consumerGroup, windowFrom, windowTo, limit),
                token).ConfigureAwait(false);

            Dictionary<long, ErrorDetail> errors = await ResolveErrorsAsync(
                [.. rows.Select(r => r.ErrorId).Where(id => id > 0).Distinct()],
                windowFrom,
                windowTo,
                token,
                connection).ConfigureAwait(false);

            PgOutboxDeliveryAttempt[] attempts = new PgOutboxDeliveryAttempt[rows.Count];

            for (int i = 0; i < rows.Count; i++)
            {
                AttemptRow row = rows[i];
                errors.TryGetValue(row.ErrorId, out ErrorDetail? error);

                attempts[i] = new PgOutboxDeliveryAttempt
                {
                    DeliveryId = row.DeliveryId,
                    ConsumerGroup = row.ConsumerGroup,
                    TaskId = row.TaskId,
                    StatusCode = row.StatusCode,
                    StatusMessage = row.StatusMessage,
                    CreatedAt = row.CreatedAt,
                    ErrorId = row.ErrorId > 0 ? row.ErrorId : null,
                    ErrorType = error?.Type,
                    ErrorMessage = error?.Message,
                };
            }

            return attempts;
        }, cancellationToken).ConfigureAwait(false);
    }

    private readonly record struct HistoryRead(
        string PayloadId,
        int TenantId,
        string? ConsumerGroup,
        DateTimeOffset WindowFrom,
        DateTimeOffset WindowTo,
        int Limit);

    private async Task<List<AttemptRow>> ReadHistoryRowsAsync(
        NpgsqlConnection connection,
        HistoryRead read,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(sql.SqlTrackHistory, connection);
        command.Parameters.Add(new NpgsqlParameter<int>(SqlParam.TenantId, read.TenantId));
        command.Parameters.Add(new NpgsqlParameter<string>(SqlParam.PayloadId, read.PayloadId));
        command.Parameters.Add(new NpgsqlParameter<long>(SqlParam.WindowFrom, read.WindowFrom.ToUnixTimeSeconds()));
        command.Parameters.Add(new NpgsqlParameter<long>(SqlParam.WindowTo, read.WindowTo.ToUnixTimeSeconds()));
        command.Parameters.Add(new NpgsqlParameter<int>(SqlParam.Limit, read.Limit));

        // Explicit NpgsqlDbType: an untyped NULL parameter cannot be bound to the `@gr IS NULL`
        // predicate, and Npgsql refuses to infer the type of a null value.
        command.Parameters.Add(new NpgsqlParameter(SqlParam.ConsumerGroupId, NpgsqlDbType.Text)
        {
            Value = read.ConsumerGroup ?? (object)DBNull.Value,
        });

        await using NpgsqlDataReader reader = await command
            .ExecuteReaderAsync(cancellationToken)
            .ConfigureAwait(false);

        List<AttemptRow> rows = [];

        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            rows.Add(new AttemptRow(
                DeliveryId: reader.GetInt64(0),
                ConsumerGroup: reader.GetString(1),
                TaskId: reader.GetInt64(2),
                StatusCode: (DeliveryStatusCode)reader.GetInt32(3),
                StatusMessage: reader.GetString(4),
                CreatedAt: reader.GetInt64(5).ToDateTimeOffsetFromUnixTimestamp(),
                ErrorId: reader.GetInt64(6)));
        }

        // The statement returns newest first so LIMIT keeps the recent attempts; the caller gets a
        // timeline, oldest first.
        rows.Reverse();
        return rows;
    }

    /// <summary>
    /// Reads the tracking projection. The SELECT list is fixed by
    /// <see cref="SqlOutboxBuilder.SqlTrackMessagesByPayload"/>, so the columns are bound by ordinal —
    /// the same reason <see cref="Commands.NpgsqlOutboxReader"/> captures ordinals instead of looking
    /// them up per row.
    /// </summary>
    private async Task<List<TraceRow>> ReadTracesAsync(
        string query,
        Action<NpgsqlCommand> bind,
        CancellationToken cancellationToken)
    {
        await using NpgsqlConnection connection = await dataSource
            .OpenDbConnectionAsync(cancellationToken)
            .ConfigureAwait(false);

        await using var command = new NpgsqlCommand(query, connection);
        bind(command);

        await using NpgsqlDataReader reader = await command
            .ExecuteReaderAsync(cancellationToken)
            .ConfigureAwait(false);

        List<TraceRow> rows = [];

        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            rows.Add(ReadTraceRow(reader));
        }

        if (rows.Count > TrackingLimits.MaxRows)
        {
            // The statement stopped at MaxRows + 1, so this is "at least", never an exact count. The
            // result is discarded rather than truncated: a partial trace reads as "these groups have
            // no state for the message", which is the opposite of what a truncated page would mean.
            throw new InvalidOperationException(
                $"The tracking read returned more than {TrackingLimits.MaxRows} rows. Narrow the "
                + "window (fromDate/toDate), pass a part, or use SearchAsync, which pages.");
        }

        return rows;
    }

    /// <summary>
    /// Binds one row of the tracking projection by ordinal, so the select list and the reader stay
    /// one contract.
    /// </summary>
    private static TraceRow ReadTraceRow(NpgsqlDataReader reader)
        => new(
            MsgSeq: reader.GetInt64(0),
            PayloadId: reader.GetString(1),
            TenantId: reader.GetInt32(2),
            Part: reader.GetString(3),
            CreatedAt: reader.GetInt64(4).ToDateTimeOffsetFromUnixTimestamp(),
            ConsumerGroup: reader.IsDBNull(5) ? null : reader.GetString(5),
            TaskId: reader.IsDBNull(6) ? null : reader.GetInt64(6),
            StatusCode: reader.IsDBNull(7) ? null : reader.GetInt32(7),
            StatusMessage: reader.IsDBNull(8) ? null : reader.GetString(8),
            Attempt: reader.IsDBNull(9) ? 0 : reader.GetInt32(9),
            TaskCreatedAt: reader.IsDBNull(10)
                ? null
                : reader.GetInt64(10).ToDateTimeOffsetFromUnixTimestamp(),
            DeliveredAt: ReadOptionalTimestamp(reader, 11),

            // Raw, unlike the delivery timestamp: 0 means "no lease recorded", but for a task
            // that is still Processing it is also an already-expired lease, so IsStuck needs
            // the number rather than a null.
            LockExpiresOn: reader.IsDBNull(12) ? 0 : reader.GetInt64(12),
            ErrorId: reader.IsDBNull(13) ? 0 : reader.GetInt64(13),
            ParentTaskId: reader.IsDBNull(14) ? null : reader.GetInt64(14),
            TraceId: reader.GetGuid(15));

    /// <summary>
    /// The task columns are <c>NOT NULL DEFAULT 0</c>, and 0 means "never" for both the delivery
    /// timestamp and the lease. A LEFT JOIN also yields NULL for a message without a task row, so both
    /// cases must read as "absent" rather than as 1970-01-01.
    /// </summary>
    private static DateTimeOffset? ReadOptionalTimestamp(NpgsqlDataReader reader, int ordinal)
    {
        if (reader.IsDBNull(ordinal)) return null;

        long value = reader.GetInt64(ordinal);

        return value == 0 ? null : value.ToDateTimeOffsetFromUnixTimestamp();
    }

    private async Task<IReadOnlyList<PgOutboxMessageTrace>> ToTracesAsync(
        List<TraceRow> rows,
        DateTimeOffset windowFrom,
        DateTimeOffset windowTo,
        CancellationToken cancellationToken)
    {
        if (rows.Count == 0) return [];

        Dictionary<long, ErrorDetail> errors = await ResolveErrorsAsync(
            [.. rows.Select(r => r.ErrorId).Where(id => id > 0).Distinct()],
            windowFrom,
            windowTo,
            cancellationToken).ConfigureAwait(false);

        // A status is "rentable" exactly while the provider's lock-and-select query still lists it
        // (SqlOutboxBuilder.LockAndSelectStatusCodes); everything else is terminal until a requeue.
        long nowUnix = _timeProvider.GetUtcNow().ToUnixTimeSeconds();

        List<TraceBucket> buckets = [];
        Dictionary<long, TraceBucket> byMsgSeq = [];

        foreach (TraceRow row in rows)
        {
            if (!byMsgSeq.TryGetValue(row.MsgSeq, out TraceBucket? bucket))
            {
                bucket = new TraceBucket(row);
                byMsgSeq.Add(row.MsgSeq, bucket);
                buckets.Add(bucket);
            }

            if (row.ConsumerGroup is null) continue;

            var status = (DeliveryStatusCode)(row.StatusCode ?? (int)DeliveryStatusCode.Pending);
            errors.TryGetValue(row.ErrorId, out ErrorDetail? error);

            bucket.Deliveries.Add(new PgOutboxDeliveryState
            {
                ConsumerGroup = row.ConsumerGroup,
                TaskId = row.TaskId,
                ParentTaskId = row.ParentTaskId,
                StatusCode = status,
                StatusMessage = row.StatusMessage ?? string.Empty,
                Attempt = row.Attempt,
                TaskCreatedAt = row.TaskCreatedAt ?? row.CreatedAt,
                DeliveredAt = row.DeliveredAt,
                LockExpiresOn = row.LockExpiresOn > 0
                    ? row.LockExpiresOn.ToDateTimeOffsetFromUnixTimestamp()
                    : null,
                ErrorId = row.ErrorId > 0 ? row.ErrorId : null,
                ErrorType = error?.Type,
                ErrorMessage = error?.Message,

                // Processing with an expired lease is how a crashed worker looks: the next poll
                // re-rents the task. It is a diagnosis, not an error status.
                IsStuck = status == DeliveryStatusCode.Processing && row.LockExpiresOn < nowUnix,
            });
        }

        PgOutboxMessageTrace[] traces = new PgOutboxMessageTrace[buckets.Count];

        for (int i = 0; i < buckets.Count; i++)
        {
            TraceBucket bucket = buckets[i];

            traces[i] = new PgOutboxMessageTrace
            {
                MsgSeq = bucket.First.MsgSeq,
                PayloadId = bucket.First.PayloadId,
                TraceId = bucket.First.TraceId,
                TenantId = bucket.First.TenantId,
                Part = bucket.First.Part,
                CreatedAt = bucket.First.CreatedAt,
                Deliveries = bucket.Deliveries,
            };
        }

        return traces;
    }

    /// <summary>
    /// Resolves the <c>__error$</c> rows of the given ids. The id is a hash of the composed exception
    /// text, so rows sharing an id also share their type and message — the first row wins and the day
    /// of each row does not have to be matched exactly.
    /// </summary>
    /// <remarks>
    /// The table is only asked about when there is at least one id to resolve, and an id greater than
    /// zero can only have been written by the insert that creates <c>__error$</c> in the first place —
    /// so the "does it exist" answer is true by the time it matters, and the catalog is consulted once
    /// for the life of the process rather than on every trace read.
    /// </remarks>
    private async Task<Dictionary<long, ErrorDetail>> ResolveErrorsAsync(
        long[] errorIds,
        DateTimeOffset windowFrom,
        DateTimeOffset windowTo,
        CancellationToken cancellationToken,
        NpgsqlConnection? existingConnection = null)
    {
        if (errorIds.Length == 0) return [];

        if (existingConnection is null)
        {
            if (!await storage.ExistsAsync(PgOutboxStorageTable.Error, cancellationToken).ConfigureAwait(false))
            {
                return [];
            }
        }
        else if (!await storage
            .ExistsAsync(PgOutboxStorageTable.Error, existingConnection, transaction: null, cancellationToken)
            .ConfigureAwait(false))
        {
            return [];
        }

        NpgsqlConnection? owned = existingConnection is null
            ? await dataSource.OpenDbConnectionAsync(cancellationToken).ConfigureAwait(false)
            : null;
        NpgsqlConnection connection = existingConnection ?? owned ?? throw new InvalidOperationException("Missing database connection.");

        try
        {
            await using var command = new NpgsqlCommand(sql.SqlTrackErrors, connection);
            command.Parameters.Add(new NpgsqlParameter<long[]>(SqlParam.ErrorIds, errorIds));

            // One day of slack below the window: the error row is keyed by the day start of the delivery
            // timestamp, and a consumer reporting a non-UTC DateTimeOffset makes that instant differ from
            // the UTC midnight the reader computes. The upper bound is the window end (now, by default).
            // The subtraction is clamped rather than thrown: the lower bound is a caller-supplied date.
            command.Parameters.Add(new NpgsqlParameter<long>(
                SqlParam.WindowFrom,
                TrackingWindow.Floor(windowFrom, TimeSpan.FromDays(1)).ToUnixTimeSeconds()));
            command.Parameters.Add(new NpgsqlParameter<long>(
                SqlParam.WindowTo,
                windowTo.ToUnixTimeSeconds()));

            Dictionary<long, ErrorDetail> errors = [];

            await using NpgsqlDataReader reader = await command
                .ExecuteReaderAsync(cancellationToken)
                .ConfigureAwait(false);

            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                long errorId = reader.GetInt64(0);

                // Same id => same text => same type and message; a second row (another day) adds nothing.
                _ = errors.TryAdd(errorId, new ErrorDetail(
                    Type: reader.GetString(1),
                    Message: reader.GetString(2)));
            }

            return errors;
        }
        finally
        {
            if (owned is not null)
            {
                await owned.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    private sealed record ErrorDetail(string Type, string Message);

    private readonly record struct TraceRow(
        long MsgSeq,
        string PayloadId,
        int TenantId,
        string Part,
        DateTimeOffset CreatedAt,
        string? ConsumerGroup,
        long? TaskId,
        long? ParentTaskId,
        int? StatusCode,
        string? StatusMessage,
        int Attempt,
        DateTimeOffset? TaskCreatedAt,
        DateTimeOffset? DeliveredAt,
        long LockExpiresOn,
        long ErrorId,
        Guid TraceId);

    private readonly record struct AttemptRow(
        long DeliveryId,
        string ConsumerGroup,
        long TaskId,
        DeliveryStatusCode StatusCode,
        string StatusMessage,
        DateTimeOffset CreatedAt,
        long ErrorId);

    /// <summary>One message while its rows are being folded: the header plus the per-group states.</summary>
    private sealed class TraceBucket(TraceRow first)
    {
        public TraceRow First { get; } = first;

        public List<PgOutboxDeliveryState> Deliveries { get; } = [];
    }
}
