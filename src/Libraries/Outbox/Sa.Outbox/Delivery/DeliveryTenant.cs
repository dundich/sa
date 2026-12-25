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

        using var consumer = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var renewal = new RenewalState(consumer);
        int delivered;
        int confirmed;
        try
        {
            var locker = RenewerLocker(deliveryMan, settings, filter, messages, renewal, cancellationToken);
            try
            {
                using (metrics?.For(settings.ProviderKey).Handler(filter, messages))
                    delivered = await deliveryCourier.Deliver(settings, filter, messages, consumer.Token);

                // Wait for any renewal already in flight, even if the consumer ignored cancellation.
                await renewal.BeginReleaseAsync(cancellationToken).ConfigureAwait(false);
                confirmed = await ReleaseMessagesAsync(deliveryMan, messages, filter, cancellationToken);
            }
            finally
            {
                await renewal.StopAsync(locker).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (cancellationToken.IsCancellationRequested)
        {
            throw new OperationCanceledException(ex.Message, ex, cancellationToken);
        }

        // A partial write gives us a count, but no mapping to the per-message outcomes.
        if (confirmed == messages.Length)
        {
            metrics?.RecordDelivery(settings.ProviderKey, settings.ConsumerGroupId, DeliveryOutcomeCounts.For(messages.Span));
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

    private LockRenewerHandle RenewerLocker<TMessage>(
        IOutboxDeliveryManager manager,
        OutboxConsumerSettings settings,
        OutboxMessageFilter filter,
        ReadOnlyMemory<IOutboxContextOperations<TMessage>> messages,
        RenewalState renewal,
        CancellationToken cancellationToken)
        => LockRenewer.KeepLocked(settings.LockRenewal, async token =>
        {
            await renewal.Gate.WaitAsync(token).ConfigureAwait(false);
            try
            {
                var current = filter with { NowDate = GetUtcNow() };
                int renewed = manager is IBatchLeaseRenewer batch
                    ? await batch.RenewBatchAsync(messages, settings.LockDuration, current, token).ConfigureAwait(false)
                    : await manager.ExtendDeliveryAsync(settings.LockDuration, current, token).ConfigureAwait(false);

                // During ReturnDelivery, completed rows legitimately leave Processing.
                if (renewed < messages.Length && !renewal.Releasing && !token.IsCancellationRequested)
                {
                    metrics?.For(settings.ProviderKey).LeaseLost(filter);
                    throw new LockRenewalException(
                        $"Renewed {renewed} of {messages.Length} leases for group '{filter.ConsumerGroupId}' "
                        + $"(tenant {filter.TenantId}, transaction '{filter.TransactId}').");
                }
            }
            catch
            {
                if (!renewal.Releasing && !token.IsCancellationRequested)
                    await renewal.CancelConsumerAsync().ConfigureAwait(false);
                throw;
            }
            finally
            {
                renewal.Gate.Release();
            }
        }, cancellationToken: cancellationToken);

    private sealed class RenewalState(CancellationTokenSource consumer)
    {
        public SemaphoreSlim Gate { get; } = new(1, 1);
        public bool Releasing { get; private set; }

        public Task CancelConsumerAsync() => consumer.CancelAsync();

        public async ValueTask StopAsync(LockRenewerHandle locker)
        {
            try
            {
                await locker.DisposeAsync().ConfigureAwait(false);
            }
            catch (LockRenewalException ex) when (Releasing)
            {
                // ReturnDelivery is authoritative for both confirmed counts and write failures.
                Activity.Current?.AddException(ex);
            }
        }

        public async Task BeginReleaseAsync(CancellationToken cancellationToken)
        {
            await Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                consumer.Token.ThrowIfCancellationRequested();
                Releasing = true;
            }
            finally
            {
                Gate.Release();
            }
        }
    }

    private static ClearingMemoryOwner<IOutboxContextOperations<TMessage>> RentMemory<TMessage>(int size)
        => new ClearingMemoryOwner<IOutboxContextOperations<TMessage>>(
            MemoryPool<IOutboxContextOperations<TMessage>>.Shared.Rent(size));
}
