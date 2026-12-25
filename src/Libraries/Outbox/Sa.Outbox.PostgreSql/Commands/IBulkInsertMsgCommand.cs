using Npgsql;
using Sa.Outbox.PlugServices;

namespace Sa.Outbox.PostgreSql.Commands;

internal interface IBulkInsertMsgCommand
{
    ValueTask<ulong> ExecuteAsync<TMessage>(
        PgWriteBatch<TMessage> batch,
        CancellationToken cancellationToken);

    /// <summary>
    /// Executes the batch on the connection of <paramref name="transaction"/>, inside it.
    /// No automatic retry: a failure leaves the caller's transaction aborted and only the caller can
    /// decide what to do with it.
    /// </summary>
    ValueTask<ulong> ExecuteAsync<TMessage>(
        PgWriteBatch<TMessage> batch,
        NpgsqlTransaction transaction,
        CancellationToken cancellationToken);
}

internal readonly record struct PgWriteBatch<TMessage>(ReadOnlyMemory<OutboxMessageBatchItem<TMessage>> Messages, OutboxPartInfo PartInfo)
{
    internal PgWriteProgress? Progress { get; init; }
}
