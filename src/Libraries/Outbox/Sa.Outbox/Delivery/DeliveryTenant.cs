using Sa.Classes;
using Sa.Outbox.PlugServices;
using Sa.Outbox.Telemetry;
using System.Buffers;
using System.Diagnostics;

namespace Sa.Outbox.Delivery;

/// <summary>
/// Processes messages for a specific tenant with locking and delivery.
/// </summary>
internal sealed class DeliveryTenant(
    IOutboxStorage storage,
    IDeliveryCourier deliveryCourier,
    IDeliveryBatcher batcher,
    FilterFactory filterFactory,
    IOutboxContextFactory contextFactory,
    TimeProvider? timeProvider = null,
    OutboxMetrics? metrics = null) : IDeliveryTenant
{

    private readonly TimeProvider _timeProvider = timeProvider ?? TimeProvider.System;

    public async Task<int> ProcessInTenant<TMessage>(
        int tenantId,
        OutboxConsumerSettings settings,
        CancellationToken cancellationToken)
    {
        var filter = CreateFilter<TMessage>(tenantId, settings);

        var batchSize = await CalculateBatchSizeAsync(settings, filter, cancellationToken);
        if (batchSize == 0) return 0;

        using var memoryOwner = RentMemory<TMessage>(batchSize);

        // The storage contracts are keyed by the provider: resolve the manager for this group once
        // per pass and thread it through, instead of resolving it three times.
        IOutboxDeliveryManager deliveryMan = storage.DeliveryManager(settings.ProviderKey);

        // Start of the measured pass, on purpose before the rent call: the histogram then covers the
        // whole storage cycle of the pass (rent, consume, write statuses), not just the consumer's
        // part of it, so a slow rent query shows up as slow delivery.
        long startedAt = Stopwatch.GetTimestamp();

        var messages = await AcquireMessagesAsync(
            deliveryMan,
            settings,
            filter,
            memoryOwner.Memory[..batchSize],
            cancellationToken);

        if (messages.IsEmpty) return 0;

        var renewal = new RenewalState();

        await using IAsyncDisposable locker = RenewerLocker(deliveryMan, settings, filter, renewal, cancellationToken);

        int delivered;
        using (metrics?.For(settings.ProviderKey).Handler(filter, messages))
            delivered = await deliveryCourier.Deliver(settings, filter, messages, cancellationToken);

        // The statuses are final once the courier's post-handle policy has run (a message the
        // consumer never touched is already an implicit Ok there), so the outcome tallies can be
        // taken before the write. They are only reported after the write succeeded: a failed
        // ReturnDelivery is not a delivery. Nothing is tallied without a metrics sink.
        DeliveryOutcomeCounts counts = metrics is null
            ? default
            : DeliveryOutcomeCounts.For(messages.Span);

        // Statuses are written next, and they are what the lock was guarding. From here on a
        // renewal may legitimately renew nothing — the rows leave Processing as soon as the first
        // status lands — so a zero must not be read as a lost lock. Without this the renewer's last
        // tick races ReturnDelivery and aborts a pass that had already delivered its whole batch.
        renewal.MarkCompleting();

        int confirmed = await ReleaseMessagesAsync(deliveryMan, messages, filter, cancellationToken);

        // A partial write gives us a count, but no mapping to the per-message outcomes.
        if (confirmed == messages.Length)
        {
            metrics?.RecordDelivery(settings.ProviderKey, settings.ConsumerGroupId, counts);
            metrics?.For(settings.ProviderKey).Confirmed(filter, messages, GetUtcNow());
        }
        else
        {
            metrics?.RecordUnconfirmed(settings.ProviderKey, settings.ConsumerGroupId, messages.Length - confirmed);
        }

        metrics?.RecordDeliveryDuration(
            settings.ProviderKey,
            settings.ConsumerGroupId,
            Stopwatch.GetElapsedTime(startedAt));

        // Only after the statuses are persisted: a context may then be recycled by the factory.
        // If ReleaseMessagesAsync throws, the contexts are left to the GC instead of being pooled.
        ReturnContexts(messages);

        // Handled count, not success count: a batch that failed entirely is still processed
        // work and must not be mistaken for an empty queue by the greedy loop.
        return delivered;
    }

    private void ReturnContexts<TMessage>(ReadOnlyMemory<IOutboxContextOperations<TMessage>> messages)
    {
        foreach (IOutboxContextOperations<TMessage> context in messages.Span)
        {
            contextFactory.ReturnToPool(context);
        }
    }

    private OutboxMessageFilter CreateFilter<TMessage>(int tenantId, OutboxConsumerSettings settings)
    {
        return filterFactory.CreateFilter<TMessage>(
            tenantId: tenantId,
            consumerGroupId: settings.ConsumerGroupId,
            now: GetUtcNow(),
            lookbackInterval: settings.LookbackInterval,
            batchingWindow: settings.BatchingWindow,
            providerKey: settings.ProviderKey);
    }

    private DateTimeOffset GetUtcNow() => _timeProvider.GetUtcNow();

    private async Task<int> CalculateBatchSizeAsync(
        OutboxConsumerSettings settings,
        OutboxMessageFilter filter,
        CancellationToken cancellationToken)
    {
        var calculatedSize = await batcher.CalculateBatchSizeAsync(
            settings.MaxBatchSize,
            filter,
            cancellationToken);

        return Math.Clamp(calculatedSize, 0, settings.MaxBatchSize);
    }

    private static async Task<ReadOnlyMemory<IOutboxContextOperations<TMessage>>> AcquireMessagesAsync<TMessage>(
        IOutboxDeliveryManager deliveryMan,
        OutboxConsumerSettings settings,
        OutboxMessageFilter filter,
        Memory<IOutboxContextOperations<TMessage>> buffer,
        CancellationToken cancellationToken)
    {
        var lockedCount = await deliveryMan.RentDelivery(
            buffer,
            settings.LockDuration,
            filter,
            cancellationToken);

        return buffer[..lockedCount];
    }


    private Task<int> ReleaseMessagesAsync<TMessage>(
        IOutboxDeliveryManager deliveryMan,
        ReadOnlyMemory<IOutboxContextOperations<TMessage>> messages,
        OutboxMessageFilter filter,
        CancellationToken cancellationToken)
    {
        return deliveryMan.ReturnDelivery(
            messages,
            filter with { NowDate = GetUtcNow() },
            cancellationToken);
    }

    private LockRenewerHandle RenewerLocker(
        IOutboxDeliveryManager deliveryMan,
        OutboxConsumerSettings settings,
        OutboxMessageFilter filter,
        RenewalState renewal,
        CancellationToken cancellationToken)
            => LockRenewer.KeepLocked(
                settings.LockRenewal
                , async t =>
                {
                    var nowDate = GetUtcNow();
                    int renewed = await deliveryMan.ExtendDeliveryAsync(
                        settings.LockDuration
                        , filter with { NowDate = nowDate }
                        , t).ConfigureAwait(false);

                    // Zero renewed rows is the provider's way of saying the lease is no longer
                    // ours: the batch was re-rented, or task_transact_id was overwritten. This is
                    // the only signal there is — the renewer itself fails on a *throwing* delegate
                    // only — so ignoring it let the consumer keep working (and later acknowledging)
                    // under a lock somebody else already owned. Reported as a lost lock, which the
                    // per-tenant pass already absorbs, instead of as a delivery failure.
                    //
                    // Except during the release itself: once the pass has finished consuming, the
                    // rows stop being Processing and a renewal legitimately matches nothing.
                    if (renewed == 0 && !t.IsCancellationRequested && !renewal.IsCompleting)
                    {
                        metrics?.For(settings.ProviderKey).LeaseLost(filter);
                        throw new LockRenewalException(
                            $"Lock renewal matched none of the messages of consumer group "
                            + $"'{filter.ConsumerGroupId}' (tenant {filter.TenantId}, transaction "
                            + $"'{filter.TransactId}'): the batch was re-rented by another worker.");
                    }
                }
                , cancellationToken: cancellationToken);

    /// <summary>
    /// Whether this pass has finished consuming and is writing the delivery statuses. Set before
    /// <c>ReturnDelivery</c>: the rows are terminal from then on, so a renewal that matches nothing
    /// is the expected outcome rather than a stolen lease.
    /// </summary>
    private sealed class RenewalState
    {
        private volatile bool _completing;

        public bool IsCompleting => _completing;

        public void MarkCompleting() => _completing = true;
    }

    private static ClearingMemoryOwner<IOutboxContextOperations<TMessage>> RentMemory<TMessage>(int size)
        => new ClearingMemoryOwner<IOutboxContextOperations<TMessage>>(
            MemoryPool<IOutboxContextOperations<TMessage>>.Shared.Rent(size));
}
