using Npgsql;
using NpgsqlTypes;
using Sa.Classes;
using Sa.Data.PostgreSql;
using Sa.Outbox.IdGen;
using Sa.Outbox.PostgreSql.Services;
using Sa.Outbox.PostgreSql.SqlBuilder;
using Sa.Outbox.PostgreSql.TypeResolve;
using Sa.Outbox.Serialization;
using System.Data;

namespace Sa.Outbox.PostgreSql.Commands;


internal sealed class BulkInsertMsgCommand(
    IPgDataSource dataSource
    , SqlOutboxBuilder sql
    , IOutboxMessageSerializer serializer
    , IOutboxIdGenerator idGenerator
    , IOutboxTypeResolver hashResolver
    , Telemetry.OutboxProviderMetrics? instruments = null
) : IBulkInsertMsgCommand
{
    public async ValueTask<ulong> ExecuteAsync<TMessage>(
        PgWriteBatch<TMessage> batch,
        CancellationToken cancellationToken)
    {
        long typeCode = await hashResolver.GetHashCodeAsync(typeof(TMessage).Name, cancellationToken);

        return await BulkWithRetry(batch, typeCode, cancellationToken);
    }

    public ValueTask<ulong> ExecuteAsync<TMessage>(
        PgWriteBatch<TMessage> batch,
        NpgsqlTransaction transaction,
        CancellationToken cancellationToken)
    {
        // Validation stays on the non-async path so a bad argument reaches the caller as a
        // synchronous throw instead of being captured in the returned task.
        ArgumentNullException.ThrowIfNull(transaction);

        return ExecuteInTransactionCoreAsync(batch, transaction, cancellationToken);
    }

    private async ValueTask<ulong> ExecuteInTransactionCoreAsync<TMessage>(
        PgWriteBatch<TMessage> batch,
        NpgsqlTransaction transaction,
        CancellationToken cancellationToken)
    {
        NpgsqlConnection connection = GetOpenConnection(transaction);

        long typeCode = await hashResolver.GetHashCodeAsync(
            typeof(TMessage).Name, connection, transaction, cancellationToken);

        await LockPublishPartsAsync(
            [PgAdvisoryKeys.ForPart(batch.PartInfo.TenantId, batch.PartInfo.Part)],
            connection, transaction, cancellationToken);

        await using NpgsqlBinaryImporter writer = await connection
            .BeginBinaryImportAsync(sql.SqlBulkMsgCopy, cancellationToken)
            .ConfigureAwait(false);

        await WriteRowsAsync(writer, typeCode, batch, cancellationToken).ConfigureAwait(false);

        if (batch.Progress is { } progress) progress.AwaitingConfirmation = true;
        ulong count = await writer.CompleteAsync(cancellationToken).ConfigureAwait(false);
        if (batch.Progress is { } confirmed) confirmed.ConfirmedCount = count;
        return count;
    }

    /// <summary>
    /// Takes the publish lock for every given part inside <paramref name="transaction"/>. The lock is
    /// what keeps <c>msg_seq</c> order equal to commit order within a part — see
    /// <see cref="SqlOutboxBuilder.SqlLockPublishParts"/> for why the cursor needs that.
    /// </summary>
    private async Task LockPublishPartsAsync(
        int[] keys,
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        CancellationToken cancellationToken)
    {
        if (keys.Length == 0) return;

        using var timer = instruments?.Database("lock");
        await using var command = new NpgsqlCommand(sql.SqlLockPublishParts, connection, transaction);
        command.AddParamPublishLock(keys);
        try
        {
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (NpgsqlException ex) when (ex is PostgresException { SqlState: "55P03" } || ex.InnerException is TimeoutException)
        {
            instruments?.Timeout();
            throw;
        }
    }

    private async Task<ulong> BulkWithRetry<TMessage>(
        PgWriteBatch<TMessage> batch,
        long typeCode,
        CancellationToken cancellationToken)
    {
        int[] keys = [PgAdvisoryKeys.ForPart(batch.PartInfo.TenantId, batch.PartInfo.Part)];

        return await PgRetryStrategy.ExecuteWithRetry(
            async t => await InsertUnderPartLockAsync(
                keys,
                async (writer, ct) =>
                {
                    await WriteRowsAsync(writer, typeCode, batch, ct).ConfigureAwait(false);
                    return await writer.CompleteAsync(ct);
                },
                batch.Progress, t),
            next: batch.Progress is { } progress ? progress.CanRetry : null,
            cancellationToken: cancellationToken);
    }

    /// <summary>
    /// Runs the COPY in a transaction of its own that also holds the publish lock. The explicit
    /// transaction is required, not incidental: a <c>pg_advisory_xact_lock</c> taken by a separate
    /// statement would be released at the end of that statement's implicit transaction, i.e. before
    /// the COPY it is supposed to cover.
    /// </summary>
    private async Task<ulong> InsertUnderPartLockAsync(
        int[] keys,
        Func<NpgsqlBinaryImporter, CancellationToken, Task<ulong>> write,
        PgWriteProgress? progress,
        CancellationToken cancellationToken)
    {
        await using NpgsqlConnection connection = await dataSource.OpenDbConnectionAsync(cancellationToken)
            .ConfigureAwait(false);

        await using NpgsqlTransaction transaction = await connection
            .BeginTransactionAsync(cancellationToken)
            .ConfigureAwait(false);

        await LockPublishPartsAsync(keys, connection, transaction, cancellationToken).ConfigureAwait(false);

        ulong written;

        // The importer must be disposed *before* the commit: until then the connector is still in
        // state 'Copy' and Npgsql refuses to run anything else on it (Commit included).
        await using (NpgsqlBinaryImporter writer = await connection
            .BeginBinaryImportAsync(sql.SqlBulkMsgCopy, cancellationToken)
            .ConfigureAwait(false))
        {
            written = await write(writer, cancellationToken).ConfigureAwait(false);
        }

        if (progress is not null) progress.AwaitingConfirmation = true;
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        if (progress is not null) progress.ConfirmedCount = written;

        return written;
    }

    private static NpgsqlConnection GetOpenConnection(NpgsqlTransaction transaction)
    {
        NpgsqlConnection connection = transaction.Connection
            ?? throw new InvalidOperationException(
                "The supplied transaction is not associated with a connection. " +
                "The transaction may already be completed.");

        if (connection.State != ConnectionState.Open)
        {
            throw new InvalidOperationException(
                "The connection of the supplied transaction is not open.");
        }

        return connection;
    }

    /// <summary>
    ///     <code>
    ///     msg_id
    ///     ,tenant_id
    ///     ,msg_part
    ///     ,msg_payload_id
    ///     ,msg_trace_id
    ///     ,msg_span_id
    ///     ,msg_trace_flags
    ///     ,msg_payload_type
    ///     ,msg_payload
    ///     ,msg_payload_size
    ///     ,msg_created_at
    ///     </code>
    /// </summary>
    private async ValueTask WriteRowsAsync<TMessage>(
        NpgsqlBinaryImporter writer,
        long payloadTypeCode,
        PgWriteBatch<TMessage> batch,
        CancellationToken cancellationToken)
    {
        using var copy = instruments?.Database("copy");
        long bytes = 0;
        using PooledMemoryStream stream = new();
        OutboxPartInfo part = batch.PartInfo;
        long createdAt = part.CreatedAt.ToUnixTimeSeconds();

        for (int i = 0; i < batch.Messages.Length; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var row = batch.Messages.Span[i];
            Guid id = idGenerator.GenId(part.CreatedAt);
            if (batch.Progress is { } preparing) preparing.SerializationIndex = i;
            int length = WritePayload(stream, row.Payload);
            if (batch.Progress is { } prepared) prepared.SerializationIndex = null;
            bytes += length;
            cancellationToken.ThrowIfCancellationRequested();

            if (batch.Progress is { } progress) progress.CopyStarted = true;
            await writer.StartRowAsync(cancellationToken).ConfigureAwait(false);
            await writer.WriteAsync(id, NpgsqlDbType.Uuid, cancellationToken).ConfigureAwait(false);
            await writer.WriteAsync(part.TenantId, NpgsqlDbType.Integer, cancellationToken).ConfigureAwait(false);
            await writer.WriteAsync(part.Part, NpgsqlDbType.Text, cancellationToken).ConfigureAwait(false);
            await writer.WriteAsync(row.PayloadId, NpgsqlDbType.Text, cancellationToken).ConfigureAwait(false);
            await writer.WriteAsync(row.TraceId, NpgsqlDbType.Uuid, cancellationToken).ConfigureAwait(false);
            await writer.WriteAsync(row.ParentSpanId, NpgsqlDbType.Bigint, cancellationToken).ConfigureAwait(false);
            await writer.WriteAsync((short)row.TraceFlags, NpgsqlDbType.Smallint, cancellationToken).ConfigureAwait(false);
            await writer.WriteAsync(payloadTypeCode, NpgsqlDbType.Bigint, cancellationToken).ConfigureAwait(false);
            await writer.WriteAsync(stream, NpgsqlDbType.Bytea, cancellationToken).ConfigureAwait(false);
            await writer.WriteAsync(length, NpgsqlDbType.Integer, cancellationToken).ConfigureAwait(false);
            await writer.WriteAsync(createdAt, NpgsqlDbType.Bigint, cancellationToken).ConfigureAwait(false);
        }
        instruments?.Bytes(bytes, part.TenantId);
    }

    private int WritePayload<TMessage>(PooledMemoryStream stream, TMessage? payload)
    {
        stream.SetLength(0); // rewind in place — the pooled buffer carries over to the next payload
        serializer.Serialize(stream, payload);
        stream.Position = 0;
        return (int)stream.Length;
    }
}
