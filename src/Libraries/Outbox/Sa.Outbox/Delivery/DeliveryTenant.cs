namespace Sa.Outbox.Delivery;

/// <summary>Runs a scheduled handler under the batch lease for one tenant.</summary>
internal sealed class DeliveryTenant(DeliveryBatchReader reader, IDeliveryCourier deliveryCourier) : IDeliveryTenant
{
    public async Task<int> ProcessInTenant<TMessage>(
        int tenantId,
        OutboxConsumerSettings settings,
        CancellationToken cancellationToken)
    {
        var batch = await reader.ReadAsync<TMessage>(tenantId, settings, settings.MaxBatchSize,
            manualManager: null, cancellationToken).ConfigureAwait(false);
        if (batch is null) return 0;

        try
        {
            int delivered;
            try
            {
                var messages = batch.Messages;
                using var handler = reader.Metrics?.For(settings.ProviderKey).Handler(batch.Filter, messages);
                delivered = await deliveryCourier.Deliver(settings, batch.Filter, messages, batch.LeaseToken)
                    .ConfigureAwait(false);
            }
            catch
            {
                await batch.FinishScheduledAsync(handled: false, cancellationToken).ConfigureAwait(false);
                throw;
            }

            await batch.FinishScheduledAsync(handled: true, cancellationToken).ConfigureAwait(false);
            return delivered;
        }
        catch (Exception ex) when (cancellationToken.IsCancellationRequested)
        {
            throw new OperationCanceledException(ex.Message, ex, cancellationToken);
        }
    }
}
