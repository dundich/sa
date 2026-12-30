using Sa.Classes;
using Sa.Outbox.PlugServices;

namespace Sa.Outbox.Delivery;

internal sealed partial class DeliveryBatch<TMessage>
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private bool _releasing;

    // Bind the timer directly to the batch so renewal needs no closure or extra lease object.
    private async Task RenewAsync(CancellationToken token)
    {
        var messages = Messages;
        await _gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var current = Filter with { NowDate = _reader.Clock.GetUtcNow(), IsReleasing = _releasing };
            int renewed = _manager is IBatchLeaseRenewer batch
                ? await batch.RenewBatchAsync(messages, _settings.LockDuration, current, token).ConfigureAwait(false)
                : await _manager.ExtendDeliveryAsync(_settings.LockDuration, current, token).ConfigureAwait(false);

            // During ReturnDelivery, completed rows legitimately leave Processing.
            if (renewed < messages.Length && !_releasing && !token.IsCancellationRequested)
            {
                _reader.Metrics?.For(_settings.ProviderKey).LeaseLost(Filter);
                throw new LockRenewalException(
                    $"Renewed {renewed} of {messages.Length} leases for group '{Filter.ConsumerGroupId}' "
                    + $"(tenant {Filter.TenantId}, transaction '{Filter.TransactId}').");
            }
        }
        catch
        {
            if (!_releasing && !token.IsCancellationRequested)
                await _consumer.CancelAsync().ConfigureAwait(false);
            throw;
        }
        finally
        {
            _gate.Release();
        }
    }

    private async ValueTask BeginReleaseAsync(CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            LeaseToken.ThrowIfCancellationRequested();
            _releasing = true;
        }
        finally
        {
            _gate.Release();
        }
    }
}
