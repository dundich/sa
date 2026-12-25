namespace Sa.Outbox.PlugServices;

/// <summary>
/// A failed poison handler may leave extra rows owned by the same transaction.
/// Count only leases belonging to the batch actually handed to the consumer.
/// </summary>
internal interface IBatchLeaseRenewer
{
    Task<int> RenewBatchAsync<TMessage>(
        ReadOnlyMemory<IOutboxContextOperations<TMessage>> messages,
        TimeSpan duration,
        OutboxMessageFilter filter,
        CancellationToken cancellationToken);
}
