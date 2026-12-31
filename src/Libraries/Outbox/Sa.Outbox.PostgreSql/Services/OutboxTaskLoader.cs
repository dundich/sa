using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using NpgsqlTypes;
using Sa.Data.PostgreSql;
using Sa.Extensions;
using Sa.Outbox.PostgreSql.Commands;
using Sa.Outbox.PostgreSql.Configuration;
using Sa.Outbox.PostgreSql.SqlBuilder;
using Sa.Outbox.PostgreSql.TypeResolve;
using System.Data;

namespace Sa.Outbox.PostgreSql.Services;

/// <summary>
///  Подгружаем новые задания для консьюмера из таблицы вх. сообщений _msg$
/// </summary>
internal sealed partial class OutboxTaskLoader(
    IPgDataSource pg,
    SqlOutboxBuilder sql,
    PgOutboxConsumeSettings consumeSettings,
    IOutboxTypeResolver hashResolver,
    IOutboxPartRepository partRepository,
    TimeProvider? timeProvider = null,
    ILogger<OutboxTaskLoader>? logger = null) : IOutboxTaskLoader
{

    private readonly ILogger _logger = logger ?? NullLogger<OutboxTaskLoader>.Instance;

    /// <summary>
    /// Advisory-lock keys by (consumer group, tenant). See
    /// <see cref="ConsumerGroupLockKeys"/> for why the map is bounded.
    /// </summary>
    private readonly ConsumerGroupLockKeys _lockKeys = new(timeProvider: timeProvider);

    private readonly record struct TaskWindow(uint Generation, long High, bool Replaying);

    internal sealed record ConsumerGroupIdentifier(string ConsumerGroupId, int TenantId);

    public async Task<LoadGroupResult> LoadNewTasksAsync(
        OutboxMessageFilter filter,
        int batchSize,
        CancellationToken cancellationToken = default)
    {
        if (batchSize < 1) return LoadGroupResult.Empty;

        try
        {
            return await LoadGroupAndShiftOffsetWithRetryAsync(filter, batchSize, cancellationToken);
        }
        catch (OperationCanceledException ex) when (cancellationToken.IsCancellationRequested)
        {
            // Do not turn a cancel into an empty queue: DeliveryJob would report idle and back
            // the poll off while the host is shutting down.
            LogCanceledLoad(_logger, ex, filter);
            throw;
        }
        catch (Exception ex) when (!ex.IsCritical())
        {
            // PgRetryStrategy has already retried transients. Swallowing what remains made a
            // broken load look like an empty queue: the cursor did not advance (no message
            // loss) but adaptive idle backed off, and the only signal was this log line.
            LogErrorLoad(_logger, ex, filter);
            throw;
        }
    }

    private async Task<LoadGroupResult> LoadGroupAndShiftOffsetWithRetryAsync(
        OutboxMessageFilter filter,
        int batchSize,
        CancellationToken cancellationToken)
    {
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                return await PgRetryStrategy.ExecuteWithRetry(
                    async t => await LoadGroupAndShiftOffsetAsync(filter, batchSize, t),
                    cancellationToken: cancellationToken);
            }
            catch (PostgresException ex) when (attempt == 0 && IsMissingTaskPartition(ex, sql.TableSettings.TaskQueue.TableName))
            {
                // Future-dated messages can target an unprepared leaf. Resolve only after
                // the failed transaction has rolled back and released its connection.
                long typeCode = await hashResolver.GetHashCodeAsync(filter.PayloadType, cancellationToken);
                await EnsureFutureTaskPartsAsync(filter, typeCode, batchSize, cancellationToken);
            }
        }
    }

    // PostgreSQL reports the partitioned parent, which can be a tenant/group branch.
    // Named CHECK constraints use the same SQLSTATE. MessageText depends on lc_messages.
    internal static bool IsMissingTaskPartition(PostgresException ex, string root)
        => ex.SqlState == PostgresErrorCodes.CheckViolation && ex.ConstraintName is null
            && ex.TableName is { } table && (table == root
                || table.StartsWith(root + PgOutboxPartitionNames.Separator, StringComparison.Ordinal));

    private async Task<LoadGroupResult> LoadGroupAndShiftOffsetAsync(
        OutboxMessageFilter filter,
        int batchSize,
        CancellationToken cancellationToken)
    {
        // Resolve the type BEFORE opening the connection/transaction: on a cold cache the resolver
        // itself opens a connection, and doing that while holding the loader's connection can
        // exhaust a small pool (or deadlock at Maximum Pool Size=1).
        long typeCode = await hashResolver.GetHashCodeAsync(filter.PayloadType, cancellationToken);

        await using var conn = await pg.OpenDbConnectionAsync(cancellationToken);

        ConsumerGroupIdentifier consumerGroup = new(filter.ConsumerGroupId, filter.TenantId);
        var entry = _lockKeys.Get(consumerGroup);
        if (entry.TryGetIdleProbe(out var probe)
            && await IsIdleAsync(conn, filter, typeCode, probe, cancellationToken)
            && entry.ConfirmIdle(probe))
        {
            return new LoadGroupResult { KnownEmpty = true, Cursor = probe.Cursor };
        }

        await using var tx = await conn.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken);
        var window = await GetCurrentOffsetAsync(consumerGroup, entry.Key, filter.Part, conn, tx, cancellationToken);
        var tasks = window.Tasks;
        var (cursor, refresh) = entry.BeginPoll(tasks.Generation, tasks.High, tasks.Replaying, window.Offset);
        if (refresh)
            cursor = await ResolveTaskFloorAsync(filter, cursor, tasks.High, conn, tx, cancellationToken);

        var batchResult = window.Offset >= window.Cap
            ? LoadGroupResult.Empty
            : await LoadTasksByOffsetAsync((window.Offset, window.Cap), typeCode, filter, batchSize, conn, tx, cancellationToken);

        if (!batchResult.IsEmpty() && batchResult.NewOffset != window.Offset)
        {
            await UpdateOffsetAsync(consumerGroup, batchResult.NewOffset, conn, tx, cancellationToken);
        }

        // COMMIT — unlock advisory lock!
        await tx.CommitAsync(cancellationToken);
        // The probe ran before this load. Its new tasks must count as progress on a later poll.
        if (refresh) entry.Advance(tasks.Generation, cursor, window.Offset);
        return batchResult with { Cursor = cursor, Entry = entry };
    }

    private async Task<bool> IsIdleAsync(
        NpgsqlConnection conn, OutboxMessageFilter filter, long typeCode,
        ConsumerGroupLockKeys.IdleProbe probe, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(sql.SqlCheckIdle, conn);
        command.AddPositional(filter.TenantId);
        command.AddPositional(filter.ConsumerGroupId);
        command.AddPositional(filter.Part);
        command.AddPositional(typeCode);
        command.AddPositional(filter.FromDate.ToUnixTimeSeconds());
        command.AddPositional(filter.ToDate.ToUnixTimeSeconds());
        command.AddPositional(probe.Cursor.Floor);
        command.AddPositional(probe.Cursor.RetryIds ?? Array.Empty<long>());
        command.Parameters.Add(new NpgsqlParameter<uint> { NpgsqlDbType = NpgsqlDbType.Oid, TypedValue = probe.Generation });
        command.AddPositional(probe.Offset);

        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) && !reader.GetBoolean(0);
    }

    // The group lock serializes normal loads. Replay takes its shared lock before
    // allocating an ID. After sampling that lock, use a fresh READ COMMITTED snapshot:
    // finished replays are visible, later ones must allocate above the sampled high.
    private async Task<TaskCursor> ResolveTaskFloorAsync(
        OutboxMessageFilter filter, TaskCursor cursor, long high, NpgsqlConnection conn,
        NpgsqlTransaction tx, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(sql.SqlTaskFloor, conn, tx);
        command.AddPositional(filter.TenantId);
        command.AddPositional(filter.ConsumerGroupId);
        command.AddPositional(cursor.Floor);
        command.AddPositional(cursor.RetryIds ?? Array.Empty<long>());
        command.AddPositional(high);
        command.AddPositional(filter.ToDate.ToUnixTimeSeconds());
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
            throw new InvalidOperationException("Missing outbox task cursor.");
        return new TaskCursor(reader.GetInt64(0), reader.IsDBNull(1) ? null : reader.GetFieldValue<long[]>(1));
    }

    private async Task EnsureFutureTaskPartsAsync(
        OutboxMessageFilter filter,
        long typeCode,
        int batchSize,
        CancellationToken cancellationToken)
    {
        List<DateTimeOffset>? futureDays = null;

        await using (NpgsqlConnection conn = await pg.OpenDbConnectionAsync(cancellationToken))
        {
            await using var daysCommand = new NpgsqlCommand(sql.SqlSelectFutureLoadDays, conn);
            daysCommand
                .AddParamTenantId(filter.TenantId)
                .AddParamConsumerGroupId(filter.ConsumerGroupId)
                .AddParamMsgPart(filter.Part)
                .AddParamLimit(batchSize)
                .AddParamNowDate(filter.NowDate)
                .AddParamWindowFrom(filter.FromDate)
                .AddParamFloorDate(ResolveDateFloor(filter.ConsumerGroupId))
                .AddParamTypeId(typeCode);

            await using NpgsqlDataReader reader = await daysCommand
                .ExecuteReaderAsync(cancellationToken)
                .ConfigureAwait(false);

            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                (futureDays ??= []).Add(reader.GetInt64(0).ToDateTimeOffsetFromUnixTimestamp());
            }
        }

        if (futureDays is null) return;

        await partRepository.EnsureTaskPartsAsync(
            futureDays.Select(day => new OutboxPartInfo(filter.TenantId, filter.ConsumerGroupId, day)),
            cancellationToken).ConfigureAwait(false);
    }

    private async Task<LoadGroupResult> LoadTasksByOffsetAsync(
        (long Offset, long Cap) window,
        long typeCode,
        OutboxMessageFilter filter,
        int batchSize,
        NpgsqlConnection conn,
        NpgsqlTransaction? tx,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(sql.SqlLoadConsumerGroup, conn, tx);

        command.AddPositional(filter.TenantId);
        command.AddPositional(filter.ConsumerGroupId);
        command.AddPositional(filter.Part);
        command.AddPositional(typeCode);
        command.AddPositional(filter.FromDate.ToUnixTimeSeconds());
        command.AddPositional(filter.NowDate.ToUnixTimeSeconds());
        command.AddPositional(batchSize);
        command.AddPositional(window.Offset);
        command.AddPositional(window.Cap);
        command.Parameters.Add(new NpgsqlParameter<long?>
        {
            NpgsqlDbType = NpgsqlDbType.Bigint,
            TypedValue = ResolveDateFloor(filter.ConsumerGroupId)?.ToUnixTimeSeconds(),
        });

        await using var reader = await command.ExecuteReaderAsync(cancellationToken);

        if (await reader.ReadAsync(cancellationToken))
        {
            // COUNT(*) is bigint. GetInt32 throws InvalidCastException on Npgsql 10, and the
            // caller used to swallow that as an empty queue — no task was ever created.
            // COUNT(*) is never NULL; the empty-insert case is a zero count, and only then is
            // max_seq (column 1) NULL, so it must not be read.
            long copiedRows = reader.GetInt64(0);
            if (copiedRows == 0)
                return LoadGroupResult.Empty;

            return new LoadGroupResult
            {
                CopiedRows = checked((int)copiedRows),
                NewOffset = reader.GetInt64(1),
            };
        }
        else
        {
            return LoadGroupResult.Empty;
        }
    }

    // Send the statements in one round trip. They must stay separate statements so
    // READ COMMITTED takes the cursor snapshot after the advisory lock has been acquired.
    private readonly string _lockAndReadOffset = sql.SqlLockOffset + "\n" + sql.SqlSelectOffset;

    private async Task<(long? Offset, long Cap, TaskWindow Tasks)> LockAndReadOffsetAsync(
        ConsumerGroupIdentifier consumerGroup,
        int key,
        string part,
        NpgsqlConnection conn,
        NpgsqlTransaction? tx,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(_lockAndReadOffset, conn, tx);
        command.AddParamPublishLock(PgAdvisoryKeys.ForPart(consumerGroup.TenantId, part))
            .AddParamAdvisoryXactLock(key)
            .AddParamTenantId(consumerGroup.TenantId)
            .AddParamConsumerGroupId(consumerGroup.ConsumerGroupId);

        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.NextResultAsync(cancellationToken) || !await reader.ReadAsync(cancellationToken))
            throw new InvalidOperationException("Outbox requires a positive increasing msg_seq sequence with CACHE 1 and NO CYCLE.");
        long high = reader.GetInt64(0);
        long taskHigh = reader.GetInt64(1);
        uint generation = reader.IsDBNull(2) ? 0 : reader.GetFieldValue<uint>(2);
        if (!await reader.NextResultAsync(cancellationToken) || !await reader.ReadAsync(cancellationToken))
            throw new InvalidOperationException("Missing outbox publisher lock snapshot.");
        long cap = reader.IsDBNull(0) ? high : Math.Min(high, reader.GetInt64(0));
        bool replaying = reader.GetBoolean(1);
        if (!await reader.NextResultAsync(cancellationToken))
            throw new InvalidOperationException("The locked outbox cursor query returned no result set.");

        return (await reader.ReadAsync(cancellationToken) ? reader.GetInt64(0) : null, cap, new TaskWindow(generation, taskHigh, replaying));
    }

    private async Task UpdateOffsetAsync(
        ConsumerGroupIdentifier consumerGroup,
        long newOffset,
        NpgsqlConnection conn,
        NpgsqlTransaction? tx,
        CancellationToken cancellationToken)
    {
        using var command = new NpgsqlCommand(sql.SqlUpdateOffset, conn, tx);

        command
            .AddParamTenantId(consumerGroup.TenantId)
            .AddParamConsumerGroupId(consumerGroup.ConsumerGroupId)
            .AddParamOffset(newOffset);

        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private async Task<(long Offset, long Cap, TaskWindow Tasks)> GetCurrentOffsetAsync(
        ConsumerGroupIdentifier consumerGroup,
        int key,
        string part,
        NpgsqlConnection conn,
        NpgsqlTransaction? tx,
        CancellationToken cancellationToken)
    {
        var (stored, cap, tasks) = await LockAndReadOffsetAsync(consumerGroup, key, part, conn, tx, cancellationToken);

        long minOffset = consumeSettings.HasFloor(consumerGroup.ConsumerGroupId)
            ? await ResolveMinOffsetAsync(consumerGroup, part, cap, conn, tx, cancellationToken)
            : 0;

        long currentOffset = stored
            ?? await InitializeOffsetAsync(consumerGroup, minOffset, conn, tx, cancellationToken);

        return (Math.Max(currentOffset, minOffset), cap, tasks);
    }

    private DateTimeOffset? ResolveDateFloor(string consumerGroupId)
        => consumeSettings.TryGetDateFloor(consumerGroupId, out DateTimeOffset floor)
            ? floor
            : null;

    /// <summary>
    /// Compute the exclusive sequence boundary within the publication lock's tenant and part.
    /// The group lock protects cursor initialization across competing delivery workers.
    /// </summary>
    private async Task<long> ResolveMinOffsetAsync(
        ConsumerGroupIdentifier consumerGroup,
        string part,
        long cap,
        NpgsqlConnection conn,
        NpgsqlTransaction? tx,
        CancellationToken cancellationToken)
    {
        var groupId = consumerGroup.ConsumerGroupId;

        if (consumeSettings.TryGetResolvedFloor(groupId, consumerGroup.TenantId, part, out long cached))
            return cached;

        long floor = 0;

        if (consumeSettings.TryGetDateFloor(groupId, out DateTimeOffset dateFloor))
        {
            using var command = new NpgsqlCommand(sql.SqlResolveDateFloor, conn, tx);

            command
                .AddParamTenantId(consumerGroup.TenantId)
                .AddParamMsgPart(part)
                .AddParamFloorDate(dateFloor);

            floor = (long)(await command.ExecuteScalarAsync(cancellationToken) ?? 0L);
        }

        // A later commit may be visible before the earliest publisher. Do not
        // cache a floor derived from that incomplete prefix.
        if (floor > cap) return cap;
        consumeSettings.SetResolvedFloor(groupId, consumerGroup.TenantId, part, floor);
        return floor;
    }

    private async Task<long> InitializeOffsetAsync(
        ConsumerGroupIdentifier consumerGroup,
        long minOffset,
        NpgsqlConnection conn,
        NpgsqlTransaction? tx,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(sql.SqlInitOffset, conn, tx);

        command
            .AddParamTenantId(consumerGroup.TenantId)
            .AddParamOffset(minOffset)
            .AddParamConsumerGroupId(consumerGroup.ConsumerGroupId);

        await command.ExecuteNonQueryAsync(cancellationToken);

        return minOffset;
    }


    public static int CalculateLockKey(ConsumerGroupIdentifier consumerGroup)
        => PgAdvisoryKeys.Fnv(consumerGroup.ToString());


    [LoggerMessage(
        EventId = 3006,
        Level = LogLevel.Warning,
        Message = "Load consumer group cancelled for filter: {Filter}")]
    static partial void LogCanceledLoad(ILogger logger, Exception exception, OutboxMessageFilter filter);


    [LoggerMessage(
        EventId = 3007,
        Level = LogLevel.Error,
        Message = "Error loading consumer group for filter: {Filter}")]
    static partial void LogErrorLoad(ILogger logger, Exception exception, OutboxMessageFilter filter);

}
