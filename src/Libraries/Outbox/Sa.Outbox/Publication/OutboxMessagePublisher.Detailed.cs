using Sa.Outbox.Metadata;
using Sa.Outbox.PlugServices;
using System.Diagnostics;

namespace Sa.Outbox.Publication;

internal sealed partial class OutboxMessagePublisher
{
    public ValueTask<OutboxPublishResult<TMessage>[]> PublishBatchDetailedAsync<TMessage>(
        IReadOnlyCollection<TMessage> messages, Func<TMessage, int> getTenantId,
        OutboxPublishOptions options = default, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(messages);
        ArgumentNullException.ThrowIfNull(getTenantId);
        cancellationToken.ThrowIfCancellationRequested();
        EnsureContextSupported(options.Context);
        return PublishDetailedCoreAsync(messages, getTenantId, options, cancellationToken);
    }

    private async ValueTask<OutboxPublishResult<TMessage>[]> PublishDetailedCoreAsync<TMessage>(
        IReadOnlyCollection<TMessage> messages, Func<TMessage, int> getTenantId,
        OutboxPublishOptions options, CancellationToken cancellationToken)
    {
        var results = Snapshot(messages, cancellationToken);
        if (results.Length == 0) return results;
        var groups = new Dictionary<int, List<int>>();
        var order = new List<int>();
        for (int i = 0; i < results.Length; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int tenant;
            try
            {
                tenant = getTenantId(results[i].Input);
            }
            catch (Exception error)
            {
                cancellationToken.ThrowIfCancellationRequested();
                RecordPublishFailure(error);
                results[i] = results[i] with { Reason = OutboxRejectionReason.InvalidInput, Error = error };
                return MarkSkipped(results, error);
            }
            results[i] = results[i] with { TenantId = tenant };
            if (!groups.TryGetValue(tenant, out var indices))
            {
                order.Add(tenant);
                indices = [];
                groups.Add(tenant, indices);
            }
            indices.Add(i);
        }

        var metadata = metadataProvider.GetMetadata<TMessage>();
        foreach (int tenant in order)
        {
            var error = await PublishTenantAsync(results, groups[tenant], tenant, metadata, options, cancellationToken)
                .ConfigureAwait(false);
            if (error is not null) return MarkSkipped(results, error);
        }
        return results;
    }

    private static OutboxPublishResult<T>[] Snapshot<T>(IReadOnlyCollection<T> messages, CancellationToken cancellationToken)
    {
        // Count is only a capacity hint. Do not lose or fabricate positions for single-pass collections.
        var results = new OutboxPublishResult<T>[Math.Min(messages.Count, 4096)];
        int index = 0;
        foreach (var input in messages)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (index == results.Length) Array.Resize(ref results, Math.Max(4, checked(index * 2)));
            results[index] = new(index, input, null, null, default, OutboxPublishStatus.Rejected, null)
            {
                Reason = OutboxRejectionReason.NotAttempted
            };
            index++;
        }
        Array.Resize(ref results, index);
        return results;
    }

    private static OutboxPublishResult<T>[] MarkSkipped<T>(OutboxPublishResult<T>[] results, Exception cause)
    {
        var skipped = new InvalidOperationException("Publication stopped after an earlier failure.", cause);
        for (int i = 0; i < results.Length; i++)
        {
            if (results[i].Reason == OutboxRejectionReason.NotAttempted && results[i].Error is null)
                results[i] = results[i] with { Error = skipped };
        }
        return results;
    }

    private async ValueTask<Exception?> PublishTenantAsync<T>(
        OutboxPublishResult<T>[] results, List<int> indices, int tenant, OutboxMessageMetadata<T> metadata,
        OutboxPublishOptions options, CancellationToken cancellationToken)
    {
        using var timer = Metrics?.For(ScopeKey).Publish(tenant);
        using PublicationActivity publish = new(Telemetry?.StartPublish(metadata.PartName, tenant, indices.Count));
        var parent = PublishParent.Capture(publish.Span ?? Activity.Current);
        var target = new OutboxWriteTarget(tenant, metadata.PartName);
        var now = timeProvider.GetUtcNow();
        foreach (var chunk in indices.Chunk(publishSettings.MaxBatchSize))
        {
            var items = new OutboxMessageBatchItem<T>[chunk.Length];
            for (int i = 0; i < chunk.Length; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                int index = chunk[i];
                try
                {
                    var item = CreateItem(results[index].Input, metadata, now, options.TraceId, in parent);
                    items[i] = item;
                    results[index] = results[index] with { PayloadId = item.PayloadId, TraceId = item.TraceId };
                }
                catch (Exception error)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    RecordPublishFailure(error, publish.Span);
                    results[index] = results[index] with { Reason = OutboxRejectionReason.InvalidInput, Error = error };
                    return error;
                }
            }

            var outcomes = await WriteDetailedAsync(new OutboxMessageBatch<T>(items, target), options.Context, cancellationToken)
                .ConfigureAwait(false);
            var failure = ApplyOutcomes(results, chunk, outcomes);
            if (failure is not null)
            {
                RecordPublishFailure(failure, publish.Span);
                return failure;
            }
        }
        return null;
    }

    private void RecordPublishFailure(Exception error, Activity? span = null)
    {
        span?.SetStatus(ActivityStatusCode.Error, error.Message);
        Metrics?.For(ScopeKey).Failure(error, false);
    }

    private static Exception? ApplyOutcomes<T>(OutboxPublishResult<T>[] results, int[] chunk, OutboxWriteResult[] outcomes)
    {
        Exception? failure = null;
        for (int i = 0; i < chunk.Length; i++)
        {
            int index = chunk[i];
            var (status, error, reason) = outcomes[i];
            if (status != OutboxPublishStatus.Accepted)
            {
                error ??= new InvalidOperationException($"Storage returned {status} without a reason.");
                failure ??= error;
            }
            results[index] = results[index] with { Status = status, Error = error, Reason = reason };
        }
        return failure;
    }

    private static bool IsValid(OutboxWriteResult item) => item.Status switch
    {
        OutboxPublishStatus.Accepted => item.Reason is null && item.Error is null,
        OutboxPublishStatus.Rejected => item.Reason is { } reason && Enum.IsDefined(reason),
        OutboxPublishStatus.Unknown => item.Reason is null,
        _ => false
    };

    private async ValueTask<OutboxWriteResult[]> WriteDetailedAsync<T>(
        OutboxMessageBatch<T> batch, object? context, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var timing = Metrics?.For(ScopeKey).Store(batch.PartInfo, batch.Count);
        using PublicationActivity store = new(Telemetry?.StartStore(ProviderName, batch.Count));
        try
        {
            var outcomes = await bulkWriter.InsertBulkDetailedAsync(batch, context, cancellationToken).ConfigureAwait(false);
            if (outcomes is null || outcomes.Length != batch.Count || outcomes.Any(static item => !IsValid(item)))
                throw new InvalidOperationException("Storage returned inconsistent per-input outcomes.");
            int accepted = outcomes.Count(static item => item.Status == OutboxPublishStatus.Accepted);
            Metrics?.RecordPublish(ScopeKey, batch.PartInfo.Part, accepted);
            if (accepted != batch.Count)
            {
                var failed = Array.Find(outcomes, static item => item.Status != OutboxPublishStatus.Accepted);
                Metrics?.For(ScopeKey).Failure(failed.Error ?? new InvalidOperationException($"Storage returned {failed.Status}."), true);
                store.Span?.SetStatus(ActivityStatusCode.Error);
            }
            return outcomes;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            cancellationToken.ThrowIfCancellationRequested();
            throw;
        }
        catch (Exception error) when (IsStorageFailure(error) || error is OperationCanceledException)
        {
            Metrics?.For(ScopeKey).Failure(error, true);
            store.Span?.SetStatus(ActivityStatusCode.Error, error.Message);
            return OutboxWriteResult.All(batch.Count, OutboxPublishStatus.Unknown, error);
        }
    }
}
