using Sa.Outbox.Delivery;

namespace Sa.Outbox.PlugServices;


/// <summary>
/// Manages outbox message delivery lifecycle including exclusive rent, return (acknowledge), and lock extension.
/// External implementations must provide the actual persistence and concurrency logic.
/// </summary>
public interface IOutboxDeliveryManager
{
    /// <summary>
    /// Exclusively take for processing for the client
    /// </summary>
    Task<int> RentDelivery<TMessage>(
        Memory<IOutboxContextOperations<TMessage>> writeBuffer,
        TimeSpan lockDuration,
        OutboxMessageFilter filter,
        CancellationToken cancellationToken);

    /// <summary>
    /// Complete the delivery
    /// </summary>
    Task<int> ReturnDelivery<TMessage>(
        ReadOnlyMemory<IOutboxContextOperations<TMessage>> messages,
        OutboxMessageFilter filter,
        CancellationToken cancellationToken);

    /// <summary>
    /// Discard provider-local state for a rented batch that the reader closed without a successful
    /// return. Called before recycling the contexts. Must not throw, acknowledge or change leases.
    /// Providers without per-context state need no cleanup.
    /// </summary>
    void DiscardDelivery<TMessage>(ReadOnlyMemory<IOutboxContextOperations<TMessage>> messages)
    {
    }

    /// <summary>
    /// Extend the delivery (retain the lock for the client)
    /// </summary>
    /// <remarks>
    /// <para>
    /// The pipeline calls this periodically while the batch is being processed (every
    /// <see cref="OutboxConsumerSettings.LockRenewal"/>) and stops the batch when the lease is no
    /// longer held, so the returned count is part of the contract, not diagnostics.
    /// </para>
    /// <para>
    /// Return the number of rented messages whose leases were extended. During consumption,
    /// a count below the batch size cancels the consumer and prevents confirmation. Once
    /// confirmation begins, a lower count is expected as completed rows leave processing.
    /// </para>
    /// </remarks>
    Task<int> ExtendDeliveryAsync(
        TimeSpan lockExpiration,
        OutboxMessageFilter filter,
        CancellationToken cancellationToken);
}
