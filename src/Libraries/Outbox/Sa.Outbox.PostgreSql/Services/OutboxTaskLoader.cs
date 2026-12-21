using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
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
    ILogger<OutboxTaskLoader>? logger = null) : IOutboxTaskLoader
{

    private readonly ILogger _logger = logger ?? NullLogger<OutboxTaskLoader>.Instance;

    /// <summary>
    /// Advisory-lock keys by (consumer group, tenant). See
    /// <see cref="ConsumerGroupLockKeys"/> for why the map is bounded.
    /// </summary>
    private readonly ConsumerGroupLockKeys _lockKeys = new();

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
            catch (PostgresException ex) when (attempt == 0 && IsMissingTaskPartition(ex))
            {
                // A publisher added a future-dated message between the partition prepass and the
                // INSERT. The transaction rolled back, so repeat once: the next pass sees the new
                // day and ensures its leaf before inserting.
            }
        }
    }

    private bool IsMissingTaskPartition(PostgresException ex)
        => ex.SqlState == PostgresErrorCodes.CheckViolation
            && ex.MessageText.Contains(sql.TableSettings.TaskQueue.TableName, StringComparison.Ordinal)
            && ex.MessageText.Contains("no partition", StringComparison.OrdinalIgnoreCase);

    private async Task<LoadGroupResult> LoadGroupAndShiftOffsetAsync(
        OutboxMessageFilter filter,
        int batchSize,
        CancellationToken cancellationToken)
    {
        // Resolve the type BEFORE opening the connection/transaction: on a cold cache the resolver
        // itself opens a connection, and doing that while holding the loader's connection can
        // exhaust a small pool (or deadlock at Maximum Pool Size=1).
        long typeCode = await hashResolver.GetHashCodeAsync(filter.PayloadType, cancellationToken);

        // Future-dated tasks are stored in the partition of their availability day, not in today's
        // partition. Ensure those leaves before holding the load transaction: partition DDL uses its
        // own connection and would otherwise compete for the pool with the loader's connection.
        await EnsureFutureTaskPartsAsync(filter, typeCode, batchSize, cancellationToken);

        await using var conn = await pg.OpenDbConnectionAsync(cancellationToken);

        await using var tx = await conn.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken);

        ConsumerGroupIdentifier consumerGroup = new(filter.ConsumerGroupId, filter.TenantId);

        long currentOffset = await GetCurrentOffsetAsync(consumerGroup, conn, tx, cancellationToken);

        var batchResult = await LoadTasksByOffsetAsync(currentOffset, typeCode, filter, batchSize, conn, tx, cancellationToken);

        if (!batchResult.IsEmpty() && batchResult.NewOffset != currentOffset)
        {
            await UpdateOffsetAsync(consumerGroup, batchResult.NewOffset, conn, tx, cancellationToken);
        }

        // COMMIT — unlock advisory lock!
        await tx.CommitAsync(cancellationToken);
        return batchResult;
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
                .AddParamFloorId(ResolveIdFloor(filter.ConsumerGroupId))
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
        long currentOffset,
        long typeCode,
        OutboxMessageFilter filter,
        int batchSize,
        NpgsqlConnection conn,
        NpgsqlTransaction? tx,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(sql.SqlLoadConsumerGroup, conn, tx);

        command
            .AddParamTenantId(filter.TenantId)
            .AddParamMsgPart(filter.Part)
            .AddParamConsumerGroupId(filter.ConsumerGroupId)
            .AddParamOffset(currentOffset)
            .AddParamLimit(batchSize)
            .AddParamNowDate(filter.NowDate)
            .AddParamWindowFrom(filter.FromDate)
            .AddParamFloorDate(ResolveDateFloor(filter.ConsumerGroupId))
            .AddParamFloorId(ResolveIdFloor(filter.ConsumerGroupId))
            .AddParamTypeId(typeCode)
            ;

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

    // Send both statements in one round trip. They must stay separate statements so
    // READ COMMITTED takes the cursor snapshot after the advisory lock has been acquired.
    private readonly string _lockAndReadOffset = sql.SqlLockOffset + "\n" + sql.SqlSelectOffset;

    private async Task<long?> LockAndReadOffsetAsync(
        ConsumerGroupIdentifier consumerGroup,
        NpgsqlConnection conn,
        NpgsqlTransaction? tx,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(_lockAndReadOffset, conn, tx);
        command.AddParamAdvisoryXactLock(_lockKeys.Get(consumerGroup))
            .AddParamTenantId(consumerGroup.TenantId)
            .AddParamConsumerGroupId(consumerGroup.ConsumerGroupId);

        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.NextResultAsync(cancellationToken))
            throw new InvalidOperationException("The locked outbox cursor query returned no result set.");

        return await reader.ReadAsync(cancellationToken) ? reader.GetInt64(0) : null;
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

    private async Task<long> GetCurrentOffsetAsync(
        ConsumerGroupIdentifier consumerGroup,
        NpgsqlConnection conn,
        NpgsqlTransaction? tx,
        CancellationToken cancellationToken)
    {
        long? stored = await LockAndReadOffsetAsync(consumerGroup, conn, tx, cancellationToken);

        long minOffset = consumeSettings.HasFloor(consumerGroup.ConsumerGroupId)
            ? await ResolveMinOffsetAsync(consumerGroup, conn, tx, cancellationToken)
            : 0;

        long currentOffset = stored
            ?? await InitializeOffsetAsync(consumerGroup, minOffset, conn, tx, cancellationToken);

        return (currentOffset > minOffset) ? currentOffset : minOffset;
    }

    private DateTimeOffset? ResolveDateFloor(string consumerGroupId)
        => !consumeSettings.TryGetGuidFloor(consumerGroupId, out _)
           && consumeSettings.TryGetDateFloor(consumerGroupId, out DateTimeOffset floor)
            ? floor
            : null;

    private Guid? ResolveIdFloor(string consumerGroupId)
        => consumeSettings.TryGetGuidFloor(consumerGroupId, out Guid floor) ? floor : null;

    /// <summary>
    /// Translates a configured floor into the exclusive <c>msg_seq</c> boundary below it — the
    /// seq of the last message that still sorts below the floor (0 when none) — once per
    /// (consumer group, tenant), and keeps the result cached in <see cref="PgOutboxConsumeSettings"/>.
    /// The resolving queries filter by <c>tenant_id</c>, so a floor cached for one tenant is not
    /// a floor for another. Runs inside the advisory lock so two workers of the same group and
    /// tenant cannot resolve different floors.
    /// <c>SqlLoadConsumerGroup</c> compares <c>msg_seq &gt; @offset</c> against this boundary, so
    /// the first message at or above the floor is the first delivered (strict semantics, same set
    /// the old UUID cursor picked with <c>msg_id &gt; @offset</c>).
    /// </summary>
    private async Task<long> ResolveMinOffsetAsync(
        ConsumerGroupIdentifier consumerGroup,
        NpgsqlConnection conn,
        NpgsqlTransaction? tx,
        CancellationToken cancellationToken)
    {
        var groupId = consumerGroup.ConsumerGroupId;

        if (consumeSettings.TryGetResolvedFloor(groupId, consumerGroup.TenantId, out long cached))
            return cached;

        long floor = 0;

        if (consumeSettings.TryGetGuidFloor(groupId, out Guid guidFloor))
        {
            using var command = new NpgsqlCommand(sql.SqlResolveMsgIdFloor, conn, tx);

            command
                .AddParamTenantId(consumerGroup.TenantId)
                .AddParamMsgId(guidFloor);

            floor = (long)(await command.ExecuteScalarAsync(cancellationToken) ?? 0L);
        }
        else if (consumeSettings.TryGetDateFloor(groupId, out DateTimeOffset dateFloor))
        {
            using var command = new NpgsqlCommand(sql.SqlResolveDateFloor, conn, tx);

            command
                .AddParamTenantId(consumerGroup.TenantId)
                .AddParamFloorDate(dateFloor);

            floor = (long)(await command.ExecuteScalarAsync(cancellationToken) ?? 0L);
        }

        consumeSettings.SetResolvedFloor(groupId, consumerGroup.TenantId, floor);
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
