namespace Sa.Outbox;

/// <summary>Pulls batches for one registered provider, message type and consumer group.</summary>
public interface IOutboxReader<TMessage>
{
    /// <summary>
    /// Poll once. A null batch size uses the group's configured maximum. An explicit size
    /// overrides it for this call. Cancellation bounds acquisition only. Always dispose the batch.
    /// </summary>
    ValueTask<IOutboxBatch<TMessage>> ReadAsync(
        int tenantId, int? batchSize = null, CancellationToken cancellationToken = default);
}

/// <summary>
/// A single rental. Renewal runs until acknowledgement, disposal or lease loss.
/// Disposing without acknowledgement leaves the messages eligible for redelivery after expiry.
/// </summary>
public interface IOutboxBatch<TMessage> : IAsyncDisposable
{
    /// <summary>Borrowed storage. Do not retain it or its contexts after starting ACK or disposal.</summary>
    ReadOnlyMemory<IOutboxContextOperations<TMessage>> Messages { get; }

    /// <summary>Cancelled on renewal failure. Stop processing when the lease is lost.</summary>
    CancellationToken LeaseToken { get; }

    /// <summary>
    /// Persist explicit outcomes, treating untouched messages as successful. A nonempty batch
    /// allows one confirmation attempt. A short write or lost lease fails the operation.
    /// An exception does not imply that no rows were confirmed.
    /// </summary>
    ValueTask AckAsync(CancellationToken cancellationToken = default);
}
