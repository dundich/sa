using Sa.Outbox.PlugServices;
using Sa.Outbox.Publication;
using StackExchange.Redis;

namespace Sa.Outbox.Redis.Commands;

internal sealed partial class PublishMessagesCommand
{
    internal async ValueTask<OutboxWriteResult[]> ExecuteDetailedAsync<T>(
        OutboxMessageBatch<T> batch, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (batch.IsEmpty) return [];
        var tenant = batch.PartInfo.TenantId;
        RedisKey key = settings.KeySettings.StreamKey(tenant, batch.PartInfo.Part, typeof(T).Name);
        var createdAt = clock.GetUtcNow().ToUnixTimeMilliseconds();
        var typeName = typeof(T).FullName ?? typeof(T).Name;
        var appends = new Task[batch.Count];
        IBatch pipeline;
        try
        {
            pipeline = database.CreateBatch();
            for (int i = 0; i < batch.Count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                NameValueEntry[] fields;
                try
                {
                    fields = CreateFields(batch.Messages.Span[i], typeName, createdAt);
                }
                catch (Exception error) when (error is not OperationCanceledException)
                {
                    return OutboxWriteResult.PreparationFailed(batch.Count, i, error);
                }
                appends[i] = pipeline.StreamAddAsync(key, fields);
            }
            cancellationToken.ThrowIfCancellationRequested();
            await database.SetAddAsync(settings.KeySettings.TenantsKey(), tenant).ConfigureAwait(false);
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            return OutboxWriteResult.All(batch.Count, OutboxPublishStatus.Rejected, error, OutboxRejectionReason.NotAttempted);
        }

        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            pipeline.Execute();
            await Task.WhenAll(appends).ConfigureAwait(false);
        }
        catch (Exception error)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return ReadOutcomes(appends, error);
        }

        await trimmer.TrimAfterPublishAsync(key, cancellationToken).ConfigureAwait(false);
        return OutboxWriteResult.All(batch.Count, OutboxPublishStatus.Accepted);
    }

    internal static OutboxWriteResult[] ReadOutcomes(Task[] appends, Exception failure)
    {
        var results = new OutboxWriteResult[appends.Length];
        for (int i = 0; i < appends.Length; i++)
        {
            var task = appends[i];
            var error = task.Exception?.InnerException;
            results[i] = task.IsCompletedSuccessfully
                ? new(OutboxPublishStatus.Accepted)
                : error is RedisServerException
                    ? new(OutboxPublishStatus.Rejected, error, OutboxRejectionReason.StorageRejected)
                    : new(OutboxPublishStatus.Unknown, error ?? failure);
        }
        return results;
    }
}
