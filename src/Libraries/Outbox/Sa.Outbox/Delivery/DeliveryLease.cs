using Sa.Classes;
using Sa.Outbox.PlugServices;
using Sa.Outbox.Telemetry;
using System.Diagnostics;

namespace Sa.Outbox.Delivery;

/// <summary>Coordinates renewal with the transition to confirmation for both pull and scheduled delivery.</summary>
internal sealed class DeliveryLease(CancellationTokenSource consumer, TimeProvider clock, OutboxMetrics? metrics)
{
    public LockRenewerHandle Start<TMessage>(
        IOutboxDeliveryManager manager,
        OutboxConsumerSettings settings,
        OutboxMessageFilter filter,
        ReadOnlyMemory<IOutboxContextOperations<TMessage>> messages,
        CancellationToken cancellationToken)
        => LockRenewer.KeepLocked(settings.LockRenewal, async token =>
        {
            await Gate.WaitAsync(token).ConfigureAwait(false);
            try
            {
                var current = filter with { NowDate = clock.GetUtcNow(), IsReleasing = Releasing };
                int renewed = manager is IBatchLeaseRenewer batch
                    ? await batch.RenewBatchAsync(messages, settings.LockDuration, current, token).ConfigureAwait(false)
                    : await manager.ExtendDeliveryAsync(settings.LockDuration, current, token).ConfigureAwait(false);

                // During ReturnDelivery, completed rows legitimately leave Processing.
                if (renewed < messages.Length && !Releasing && !token.IsCancellationRequested)
                {
                    metrics?.For(settings.ProviderKey).LeaseLost(filter);
                    throw new LockRenewalException(
                        $"Renewed {renewed} of {messages.Length} leases for group '{filter.ConsumerGroupId}' "
                        + $"(tenant {filter.TenantId}, transaction '{filter.TransactId}').");
                }
            }
            catch
            {
                if (!Releasing && !token.IsCancellationRequested)
                    await CancelConsumerAsync().ConfigureAwait(false);
                throw;
            }
            finally
            {
                Gate.Release();
            }
        }, cancellationToken: cancellationToken);

    private SemaphoreSlim Gate { get; } = new(1, 1);
    private bool Releasing { get; set; }

    private Task CancelConsumerAsync() => consumer.CancelAsync();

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
