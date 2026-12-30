using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Sa.Data.PostgreSql;
using Sa.Outbox.PostgreSql.SqlBuilder;

namespace Sa.Outbox.PostgreSql.Commands;

internal sealed partial class FinishDeliveryCommand(
    IPgDataSource dataSource,
    SqlOutboxBuilder sqlBuilder,
    ILogger<FinishDeliveryCommand>? logger = null) : IFinishDeliveryCommand
{
    private readonly ILogger _logger = logger ?? NullLogger<FinishDeliveryCommand>.Instance;

    public async Task<int> ExecuteAsync<TMessage>(
        ReadOnlyMemory<IOutboxContextOperations<TMessage>> messages,
        IReadOnlyDictionary<long, ErrorInfo> errors,
        OutboxMessageFilter filter,
        CancellationToken cancellationToken)
    {
        if (messages.IsEmpty) return 0;

        int expected = messages.Length;
        int total = 0;
        while (!messages.IsEmpty)
        {
            int length = Math.Min(messages.Length, SqlCacheSplitter.DefaultMaxLen);
            var slice = messages[..length];
            messages = messages[length..];

            total += await dataSource.ExecuteNonQueryAsync(
                sqlBuilder.SqlFinishDelivery,
                cmd => FillCommandParameters(cmd, slice.Span, errors, filter),
                cancellationToken);
        }

        // `total` is the rowcount of the UPDATE, not of the preceding INSERT INTO __log$:
        // for a WITH ... UPDATE, PostgreSQL reports the top-level statement's tag. A shortfall
        // therefore means some task rows no longer matched the WHERE — in practice the batch's
        // lock had already expired and been taken by another worker, which rewrote
        // task_transact_id. That is at-least-once doing its job, not a lost message, so log the
        // affected transaction alongside the aggregate unconfirmed message counter.
        if (total != expected)
        {
            LogStolenBatch(
                _logger,
                filter.ConsumerGroupId,
                filter.TenantId,
                filter.TransactId,
                expected,
                total);
        }

        return total;
    }

    [LoggerMessage(
        EventId = 3008,
        Level = LogLevel.Warning,
        Message = "Finished {Updated} of {Expected} tasks for consumer group '{ConsumerGroup}' (tenant {TenantId}, transaction '{TransactId}'): the difference lost the lock to another worker and will be re-delivered. The consumer is expected to be idempotent.")]
    static partial void LogStolenBatch(
        ILogger logger,
        string consumerGroup,
        int tenantId,
        string transactId,
        int expected,
        int updated);

    private static void FillCommandParameters<TMessage>(
        NpgsqlCommand cmd,
        ReadOnlySpan<IOutboxContextOperations<TMessage>> messages,
        IReadOnlyDictionary<long, ErrorInfo> errors,
        OutboxMessageFilter filter)
    {
        // Equal lengths are required: PostgreSQL pads shorter unnest inputs with NULLs.
        // Exact arrays also keep a partial final chunk free of stale or unused rows.
        int count = messages.Length;
        var codes = new int[count];
        var texts = new string[count];
        var created = new long[count];
        var payloadIds = new string[count];
        var taskIds = new long[count];
        var expires = new long[count];
        var taskCreated = new long[count];
        var errorIds = new long[count];

        for (int i = 0; i < count; i++)
        {
            var context = messages[i];
            var result = context.DeliveryResult;
            var delivery = context.DeliveryInfo;
            bool persisted = errors.TryGetValue(delivery.TaskId, out ErrorInfo error);
            codes[i] = (int)result.Code;
            texts[i] = (persisted && string.IsNullOrEmpty(result.Message)
                ? context.Exception?.Message
                : result.Message) ?? string.Empty;
            created[i] = result.CreatedAt.ToUnixTimeSeconds();
            payloadIds[i] = context.PayloadId;
            taskIds[i] = delivery.TaskId;
            expires[i] = (result.CreatedAt + context.PostponeDelay).ToUnixTimeSeconds();
            taskCreated[i] = delivery.PartInfo.CreatedAt.ToUnixTimeSeconds();
            errorIds[i] = persisted ? error.ErrorId : 0;
        }

        cmd.Parameters.Add(new NpgsqlParameter<int[]>(SqlParam.StatusCode, codes));
        cmd.Parameters.Add(new NpgsqlParameter<string[]>(SqlParam.StatusMessage, texts));
        cmd.Parameters.Add(new NpgsqlParameter<long[]>(SqlParam.CreatedAt, created));
        cmd.Parameters.Add(new NpgsqlParameter<string[]>(SqlParam.PayloadId, payloadIds));
        cmd.Parameters.Add(new NpgsqlParameter<long[]>(SqlParam.TaskId, taskIds));
        cmd.Parameters.Add(new NpgsqlParameter<long[]>(SqlParam.LockExpiresOn, expires));
        cmd.Parameters.Add(new NpgsqlParameter<long[]>(SqlParam.TaskCreatedAt, taskCreated));
        cmd.Parameters.Add(new NpgsqlParameter<long[]>(SqlParam.ErrorId, errorIds));
        cmd.AddParamTenantId(filter.TenantId)
            .AddParamConsumerGroupId(filter.ConsumerGroupId)
            .AddParamFromDate(filter.FromDate)
            .AddParamTransactId(filter.TransactId);
    }
}
