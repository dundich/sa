using Npgsql;
using Sa.Outbox.PlugServices;
using Sa.Outbox.PostgreSql.Commands;

namespace Sa.Outbox.PostgreSql.Services.Plug;

internal sealed class OutboxBulkWriter(
    IBulkInsertMsgCommand bulkCmd,
    IOutboxPartRepository partRepository,
    IPgOutboxDatabaseGuard databaseGuard,
    PgOutboxSchema schema,
    PgOutboxRoutes routes,
    TimeProvider clock) : IOutboxBulkWriter
{
    public async ValueTask<ulong> InsertBulk<TMessage>(
        OutboxMessageBatch<TMessage> batch,
        object? context,
        CancellationToken cancellationToken = default)
        => await WriteAsync(batch, ResolveTransaction(context), new PgWriteProgress(), cancellationToken).ConfigureAwait(false);

    public ValueTask<OutboxWriteResult[]> InsertBulkDetailedAsync<TMessage>(
        OutboxMessageBatch<TMessage> batch, object? context, CancellationToken cancellationToken = default)
        => WriteDetailedAsync(batch, ResolveTransaction(context), cancellationToken);

    private async ValueTask<OutboxWriteResult[]> WriteDetailedAsync<TMessage>(
        OutboxMessageBatch<TMessage> batch, NpgsqlTransaction? transaction, CancellationToken cancellationToken)
    {
        var progress = new PgWriteProgress();
        try
        {
            ulong count = await WriteAsync(batch, transaction, progress, cancellationToken).ConfigureAwait(false);
            return OutboxWriteResult.FromCount(batch.Count, count);
        }
        catch (Exception error) when (error is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            return progress.Failure(batch.Count, error);
        }
    }

    private async ValueTask<ulong> WriteAsync<TMessage>(
        OutboxMessageBatch<TMessage> batch, NpgsqlTransaction? transaction, PgWriteProgress progress,
        CancellationToken cancellationToken)
    {
        // Reject foreign transactions before creating partitions in the Outbox database.
        if (transaction is not null) databaseGuard.EnsureSameDatabase(transaction);
        if (batch.IsEmpty) return 0;
        cancellationToken.ThrowIfCancellationRequested();
        routes.ValidatePublish<TMessage>(batch.PartInfo.Part);

        await schema.EnsureAsync(cancellationToken).ConfigureAwait(false);

        var part = new OutboxPartInfo(batch.PartInfo.TenantId, batch.PartInfo.Part, clock.GetUtcNow());
        var stamped = new PgWriteBatch<TMessage>(batch.Messages, part, progress);
        await partRepository.EnsureMsgPartsAsync([part], cancellationToken);

        return transaction is null
            ? await bulkCmd.ExecuteAsync(stamped, cancellationToken)
            : await bulkCmd.ExecuteAsync(stamped, transaction, cancellationToken);
    }

    private static NpgsqlTransaction? ResolveTransaction(object? context)
        => context switch
        {
            null => null,
            NpgsqlTransaction tx => tx,
            _ => throw new ArgumentException(
                $"Unsupported publish context of type '{context.GetType().FullName}'. " +
                "Expected an NpgsqlTransaction.",
                nameof(context)),
        };
}
