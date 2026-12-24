using Npgsql;
using Sa.Outbox.PlugServices;
using Sa.Outbox.PostgreSql.Commands;

namespace Sa.Outbox.PostgreSql.Services.Plug;

internal sealed class OutboxBulkWriter(
    IBulkInsertMsgCommand bulkCmd,
    IOutboxPartRepository partRepository,
    IPgOutboxDatabaseGuard databaseGuard,
    PgOutboxSchema schema, TimeProvider clock) : IOutboxBulkWriter
{
    public async ValueTask<ulong> InsertBulk<TMessage>(
        OutboxMessageBatch<TMessage> batch,
        object? context,
        CancellationToken cancellationToken = default)
    {
        NpgsqlTransaction? transaction = ResolveTransaction(context);

        // The guard runs before any partition bookkeeping so a foreign transaction fails fast
        // without creating leftover partitions in the Outbox database.
        if (transaction is not null)
        {
            databaseGuard.EnsureSameDatabase(transaction);
        }

        if (batch.IsEmpty) return 0;

        await schema.EnsureAsync(cancellationToken).ConfigureAwait(false);

        var part = new OutboxPartInfo(batch.PartInfo.TenantId, batch.PartInfo.Part, clock.GetUtcNow());
        var stamped = new PgWriteBatch<TMessage>(batch.Messages, part);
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
