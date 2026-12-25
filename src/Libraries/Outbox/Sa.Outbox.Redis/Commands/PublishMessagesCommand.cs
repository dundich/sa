using Sa.Outbox.PlugServices;
using Sa.Outbox.Redis.Configuration;
using Sa.Outbox.Redis.Services;
using Sa.Outbox.Serialization;
using StackExchange.Redis;

namespace Sa.Outbox.Redis.Commands;

/// <summary>
/// Appends a publish batch to its stream.
/// </summary>
internal sealed partial class PublishMessagesCommand(
    IDatabase database,
    RedisOutboxSettings settings,
    IOutboxMessageSerializer serializer,
    RedisOutboxTrimmer trimmer, TimeProvider clock)
{
    public async ValueTask<ulong> ExecuteAsync<TMessage>(
        OutboxMessageBatch<TMessage> batch,
        CancellationToken cancellationToken)
    {
        if (batch.IsEmpty) return 0;

        // Before the first XADD: StackExchange.Redis cannot cancel a command once it is queued,
        // so the only honest place to honour the token is here. Past this line the batch is
        // appended even if the token is cancelled during the round trip.
        cancellationToken.ThrowIfCancellationRequested();

        int tenantId = batch.PartInfo.TenantId;
        string part = batch.PartInfo.Part;
        long createdAt = clock.GetUtcNow().ToUnixTimeMilliseconds();

        RedisKey streamKey = settings.KeySettings.StreamKey(tenantId, part, typeof(TMessage).Name);
        string typeName = typeof(TMessage).FullName ?? typeof(TMessage).Name;

        // Pipelined, not atomic: each message is an independent XADD. Nothing here has to hold
        // across messages, so a MULTI/EXEC (or a Lua script) would only add overhead.
        IBatch redisBatch = database.CreateBatch();
        List<Task> appends = new(batch.Messages.Length);

        foreach (OutboxMessageBatchItem<TMessage> item in batch.Messages.Span)
        {
            var fields = CreateFields(item, typeName, createdAt);
            appends.Add(redisBatch.StreamAddAsync(streamKey, fields));
        }

        // A partial pipeline or a disconnect after dispatch must never leave successful
        // appends invisible to tenant discovery. Serialization is still entirely local.
        cancellationToken.ThrowIfCancellationRequested();
        await database.SetAddAsync(settings.KeySettings.TenantsKey(), tenantId).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        redisBatch.Execute();
        await Task.WhenAll(appends).ConfigureAwait(false);

        // Retention is throttled per stream inside the trimmer, so this is a no-op on most batches.
        await trimmer
            .TrimAfterPublishAsync(streamKey, cancellationToken)
            .ConfigureAwait(false);

        return (ulong)appends.Count;
    }

    private NameValueEntry[] CreateFields<TMessage>(
        OutboxMessageBatchItem<TMessage> item, string typeName, long createdAt)
    {
        NameValueEntry[] fields = new NameValueEntry[item.ParentSpanId == 0 ? 5 : 7];
        fields[0] = new(RedisOutboxFields.PayloadId, item.PayloadId);
        fields[1] = new(RedisOutboxFields.TraceId, item.TraceId.ToString("D"));
        fields[2] = new(RedisOutboxFields.PayloadType, typeName);
        fields[3] = new(RedisOutboxFields.CreatedAt, createdAt);
        fields[4] = new(RedisOutboxFields.Payload, OutboxPayloadCodec.Serialize(serializer, item.Payload));
        if (item.ParentSpanId != 0)
        {
            fields[5] = new(RedisOutboxFields.SpanId, item.ParentSpanId);
            fields[6] = new(RedisOutboxFields.TraceFlags, (int)item.TraceFlags);
        }
        return fields;
    }
}
