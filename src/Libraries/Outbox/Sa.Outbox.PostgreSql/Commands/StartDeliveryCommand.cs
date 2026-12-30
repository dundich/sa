using Npgsql;
using Sa.Data.PostgreSql;
using Sa.Outbox.Delivery;
using Sa.Outbox.PostgreSql.Configuration;
using Sa.Outbox.PostgreSql.SqlBuilder;
using Sa.Outbox.PostgreSql.TypeResolve;
using Sa.Outbox.Serialization;
using System.Text.Json;

namespace Sa.Outbox.PostgreSql.Commands;

internal sealed class StartDeliveryCommand(
    IOutboxContextFactory contextFactory
    , IPgDataSource dataSource
    , SqlOutboxBuilder sql
    , IOutboxMessageSerializer serializer
    , IOutboxTypeResolver hashResolver
    , NpgsqlOutboxReader outboxReader,
    string providerKey) : IStartDeliveryCommand
{

    private readonly PgMessageIdentity _identity = new(providerKey, sql.TableSettings.GetQualifiedMsgTableName());

    public Task<int> ExecuteFill<TMessage>(
        Memory<IOutboxContextOperations<TMessage>> writeBuffer,
        TimeSpan lockDuration,
        OutboxMessageFilter filter,
        RentState state,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(state);

        return ExecuteFillCoreAsync(writeBuffer, lockDuration, filter, state, cancellationToken);
    }

    private async Task<int> ExecuteFillCoreAsync<TMessage>(
        Memory<IOutboxContextOperations<TMessage>> writeBuffer,
        TimeSpan lockDuration,
        OutboxMessageFilter filter,
        RentState state,
        CancellationToken cancellationToken)
    {
        int batchSize = writeBuffer.Length;
        long typeCode = await hashResolver.GetHashCodeAsync(filter.PayloadType, cancellationToken);
        string fullTypeName = typeof(TMessage).FullName ?? typeof(TMessage).Name;

        // Column ordinals are resolved once, on the first row, and read by index afterwards (M3).
        // A malformed payload must not unwind the whole rent statement: the task has already been
        // flipped to Processing by the UPDATE CTE. Failed rows are recorded separately and
        // finalized by the delivery manager after the healthy contexts are handed back.
        NpgsqlOutboxReader.TaskQueueReader.Ordinals ordinals = default;
        NpgsqlOutboxReader.MsgReader.Ordinals msgOrdinals = default;
        bool haveOrdinals = false;
        int written = 0;

        await dataSource.ExecuteReaderAsync(state.Cursor.RetryIds is null ? sql.SqlLockAndSelect : sql.SqlLockAndSelectWithRetries
            , (reader, i) =>
            {
                if (!haveOrdinals)
                {
                    ordinals = outboxReader.TaskQueue.GetOrdinals(reader);
                    msgOrdinals = outboxReader.Message.GetOrdinals(reader);
                    haveOrdinals = true;
                }

                // Only data-format errors belong to a row. Configuration, I/O and lifetime
                // failures must abort rent so a deployment issue cannot park the whole queue.
                long sequence = NpgsqlOutboxReader.TaskQueueReader.GetMsgSeq(reader, in ordinals);
                Guid outboxId = _identity.ToOutboxId(sequence);
                long taskId = NpgsqlOutboxReader.TaskQueueReader.GetTaskId(reader, in ordinals);
                string payloadId = NpgsqlOutboxReader.TaskQueueReader.GetMgsPayloadId(reader, in ordinals);
                // SqlLockAndSelect restricts every row to this tenant, part and consumer group.
                int tenantId = filter.TenantId;
                string part = filter.Part;
                int attempt = NpgsqlOutboxReader.TaskQueueReader.GetDeliveryAttempt(reader, in ordinals);
                if (reader.GetBoolean(ordinals.MissingOriginal))
                {
                    state.AddFailure(new RentFailure(outboxId, taskId, payloadId, Guid.Empty, fullTypeName,
                        filter.ConsumerGroupId, tenantId, part, attempt, default, new InvalidOperationException("MessageExpired"), true));
                    return;
                }
                Guid traceId = NpgsqlOutboxReader.MsgReader.GetTraceId(reader, in msgOrdinals);
                // Only a custom poison handler needs the original bytes after the reader advances.
                byte[]? payloadBytes = state.KeepOriginals
                    ? NpgsqlOutboxReader.MsgReader.GetPayloadBytes(reader, in msgOrdinals)
                    : null;
                Stream stream = payloadBytes is null
                    ? NpgsqlOutboxReader.MsgReader.GetMgsPayload(reader, in msgOrdinals)
                    : new MemoryStream(payloadBytes, writable: false);
                TMessage payload;
                using (stream)
                {
                    try
                    {
                        payload = serializer.Deserialize<TMessage>(stream)
                            ?? throw new InvalidDataException(
                                $"The PostgreSQL Outbox message '{outboxId}' of type '{fullTypeName}' deserialized to null.");
                    }
                    catch (Exception ex) when (ex is JsonException or InvalidDataException or FormatException)
                    {
                        state.AddFailure(new RentFailure(
                            OutboxId: outboxId,
                            TaskId: taskId,
                            PayloadId: payloadId,
                            TraceId: traceId,
                            PayloadType: fullTypeName,
                            ConsumerGroup: filter.ConsumerGroupId,
                            TenantId: tenantId,
                            Part: part,
                            Attempt: attempt,
                            Payload: payloadBytes ?? [],
                            Exception: ex));
                        return;
                    }
                }

                OutboxDeliveryMessage<TMessage> deliveryMessage = Read<TMessage>(
                    reader,
                    payload,
                    in ordinals,
                    filter, new RentedRow(outboxId, payloadId, taskId, attempt, traceId,
                        reader.GetInt64(msgOrdinals.SpanId), (byte)reader.GetInt16(msgOrdinals.TraceFlags)));

                // The factory is user code, not a deserializer: its failure aborts the rent instead
                // of producing a poison task. The buffer is published only after Create succeeds so
                // a returned count can never include an uninitialized slot.
                IOutboxContextOperations<TMessage> context = contextFactory.Create<TMessage>(deliveryMessage);
                if (payloadBytes is not null)
                    state.Remember(context, payloadBytes);
                writeBuffer.Span[written] = context;
                written++;
            }
            , cmd => BindRent(cmd, state, filter, typeCode, batchSize, lockDuration)
            , cancellationToken);

        return written;
    }

    private static void BindRent(NpgsqlCommand cmd, RentState state, OutboxMessageFilter filter,
        long typeCode, int batchSize, TimeSpan lockDuration)
    {
        cmd.AddPositional(filter.TenantId);
        cmd.AddPositional(filter.ConsumerGroupId);
        cmd.AddPositional(filter.Part);
        cmd.AddPositional(typeCode);
        cmd.AddPositional(filter.FromDate.ToUnixTimeSeconds());
        cmd.AddPositional(filter.ToDate.ToUnixTimeSeconds());
        cmd.AddPositional(batchSize);
        cmd.AddPositional(filter.TransactId);
        cmd.AddPositional((state.Clock.GetUtcNow() + lockDuration).ToUnixTimeSeconds());
        cmd.AddPositional(state.Cursor.Floor);
        if (state.Cursor.RetryIds is { } retryIds) cmd.AddPositional(retryIds);
    }

    private static OutboxDeliveryMessage<TMessage> Read<TMessage>(
        NpgsqlDataReader reader,
        TMessage payload,
        in NpgsqlOutboxReader.TaskQueueReader.Ordinals o,
        OutboxMessageFilter filter,
        RentedRow row)
    {
        var outboxPart = new OutboxPartInfo(filter.TenantId, filter.Part,
            NpgsqlOutboxReader.TaskQueueReader.GetMsgCreatedAt(reader, in o));
        var taskPart = new OutboxPartInfo(filter.TenantId, filter.ConsumerGroupId,
            NpgsqlOutboxReader.TaskQueueReader.GetTaskCreatedAt(reader, in o));
        var deliveryInfo = new OutboxTaskDeliveryInfo(
            row.TaskId,
            NpgsqlOutboxReader.TaskQueueReader.GetDeliveryId(reader, in o),
            row.Attempt,
            NpgsqlOutboxReader.TaskQueueReader.GetErrorId(reader, in o),
            ReadStatus(reader, in o),
            taskPart);

        // The rent token is the provider's own row identity: task + delivery attempt. The
        // pipeline hands it back on ReturnDelivery, so this command never has to reconstruct it
        // from the public OutboxId or from DeliveryInfo.
        return new OutboxDeliveryMessage<TMessage>(
            OutboxId: row.OutboxId,
            PayloadId: row.PayloadId,
            Payload: payload,
            PartInfo: outboxPart,
            DeliveryInfo: deliveryInfo,
            RentToken: new OutboxRentToken(deliveryInfo.TaskId, deliveryInfo.DeliveryId))
        {
            TraceId = row.TraceId,
            ParentSpanId = row.SpanId,
            TraceFlags = row.Flags,
        };
    }

    private readonly record struct RentedRow(
        Guid OutboxId, string PayloadId, long TaskId, int Attempt, Guid TraceId, long SpanId, byte Flags);

    private static DeliveryStatus ReadStatus(NpgsqlDataReader reader, in NpgsqlOutboxReader.TaskQueueReader.Ordinals o)
    {
        int code = NpgsqlOutboxReader.TaskQueueReader.GetDeliveryStatusCode(reader, in o);
        string message = NpgsqlOutboxReader.TaskQueueReader.GetDeliveryStatusMessage(reader, in o);
        DateTimeOffset createAt = NpgsqlOutboxReader.TaskQueueReader.GetDeliveryCreatedAt(reader, in o);
        return new DeliveryStatus((DeliveryStatusCode)code, message, createAt);
    }

}
