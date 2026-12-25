using Sa.Outbox.Redis.Configuration;
using StackExchange.Redis;

namespace Sa.Outbox.Redis.Services;

/// <summary>
/// Resets the idle time of the entries rented by one delivery call, so a slow batch is not stolen
/// while it is still being processed.
/// </summary>
/// <remarks>
/// The consumer name of a delivery call is its prefixed <c>TransactId</c>, so <c>XPENDING</c> lists exactly
/// the entries this call still owns. <c>XCLAIM … JUSTID</c> then sets their last-delivery time to
/// now without incrementing the delivery counter — a renewal is not a delivery attempt.
/// </remarks>
internal sealed class ExtendDeliveryCommand(IDatabase database, RedisOutboxSettings settings)
{
    public Task<int> RenewBatchAsync<TMessage>(
        ReadOnlyMemory<IOutboxContextOperations<TMessage>> messages,
        OutboxMessageFilter filter,
        CancellationToken cancellationToken)
        => OwnedEntries.RenewBatchAsync(database,
            settings.KeySettings.StreamKey(filter.TenantId, filter.Part, filter.PayloadType),
            filter, messages, cancellationToken);

    public Task<int> ExecuteAsync(
        TimeSpan lockExpiration,
        OutboxMessageFilter filter,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        RedisKey streamKey = settings.KeySettings.StreamKey(filter.TenantId, filter.Part, filter.PayloadType);
        return OwnedEntries.RenewAsync(database, streamKey, filter, cancellationToken);
    }
}
