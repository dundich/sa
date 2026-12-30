using Sa.Outbox.PlugServices;
using Sa.Outbox.Telemetry;
using System.Buffers;
using System.Diagnostics;
using System.Runtime.CompilerServices;

namespace Sa.Outbox.Delivery;

/// <summary>Acquires a batch and transfers ownership of its buffer to the active lease.</summary>
internal sealed class DeliveryBatchReader(
    IOutboxStorage storage,
    IDeliveryBatcher batcher,
    FilterFactory filters,
    IOutboxContextFactory contexts,
    TimeProvider? timeProvider = null,
    OutboxMetrics? metrics = null)
{
    internal TimeProvider Clock { get; } = timeProvider ?? TimeProvider.System;
    internal OutboxMetrics? Metrics { get; } = metrics;

    // A manual reader binds its manager once. Scheduled passes can span different providers.
    // Both adapters await this private rental exactly once, even when storage suspends.
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    internal async ValueTask<DeliveryBatch<TMessage>?> ReadAsync<TMessage>(
        int tenantId, OutboxConsumerSettings settings, int limit,
        IOutboxDeliveryManager? manualManager, CancellationToken cancellationToken)
    {
        var filter = filters.CreateFilter<TMessage>(tenantId, settings.ConsumerGroupId, Clock.GetUtcNow(),
            settings.LookbackInterval, settings.BatchingWindow, settings.ProviderKey);
        int size = await batcher.CalculateBatchSizeAsync(limit, filter, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        if (size <= 0) return null;

        size = Math.Min(size, limit);
        var manager = manualManager ?? storage.DeliveryManager(settings.ProviderKey);
        var buffer = ArrayPool<IOutboxContextOperations<TMessage>>.Shared.Rent(size);
        int count = 0;
        try
        {
            long startedAt = manualManager is null && Metrics != null ? Stopwatch.GetTimestamp() : 0;
            count = await manager.RentDelivery(buffer.AsMemory(0, size), settings.LockDuration, filter, cancellationToken)
                .ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            if (count == 0) return null;

            // Manual cancellation bounds acquisition only. A scheduled lease follows the host.
            var batch = new DeliveryBatch<TMessage>(this, manager, settings, filter, buffer, count,
                manualManager is null ? cancellationToken : CancellationToken.None)
            {
                StartedAt = startedAt
            };
            buffer = null;
            return batch;
        }
        finally
        {
            if (buffer != null) Release(manager, buffer, count, confirmed: false);
        }
    }

    internal void Release<TMessage>(IOutboxDeliveryManager manager,
        IOutboxContextOperations<TMessage>[] buffer, int count, bool confirmed)
    {
        try
        {
            if (!confirmed && count > 0) manager.DiscardDelivery<TMessage>(buffer.AsMemory(0, count));
            foreach (var context in buffer.AsSpan(0, count)) contexts.ReturnToPool(context);
        }
        finally
        {
            ArrayPool<IOutboxContextOperations<TMessage>>.Shared.Return(buffer, clearArray: true);
        }
    }
}
