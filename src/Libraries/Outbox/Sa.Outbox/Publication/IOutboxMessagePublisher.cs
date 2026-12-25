namespace Sa.Outbox.Publication;

/// <summary>
/// Defines a contract for publishing outbox messages.
/// </summary>
/// <remarks>
/// <para>
/// Cancellation is best effort rather than transactional across the whole call. Nothing is stored
/// once the token has been observed, but a publish larger than <c>MaxBatchSize</c> is split into
/// independently committed chunks: a cancellation that lands between them keeps the chunks already
/// committed, and the exception carries no count. A cancelled publish may therefore still have
/// stored messages — a caller that retries must make its messages idempotent (the outbox is
/// at-least-once by design).
/// </para>
/// <para>
/// A provider whose storage commands cannot observe the token (Redis cannot cancel an XADD that is
/// already in flight) checks it at the seam instead, before the first write of each chunk.
/// </para>
/// <para>
/// For the count-returning methods, a storage failure surfaces as <see cref="Sa.Outbox.Exceptions.OutboxPublishException"/>, which
/// carries the messages of the failing chunk and how many had already been accepted. The failed
/// chunk is not rolled back by the core: a publish larger than <c>MaxBatchSize</c> keeps the chunks
/// accepted before it. Redis can store part of a pipeline before a connection failure. Retry is therefore at-least-once and must be
/// idempotent on the payload id. Inside a caller-supplied publish context (for example a database
/// transaction) nothing is committed until the caller commits, so <c>Sent</c> counts accepted, not
/// committed, messages. Cancellation, argument errors and unsupported contexts are not wrapped and
/// reach the caller unchanged; every other exception is treated as a storage failure.
/// </para>
/// </remarks>
public interface IOutboxMessagePublisher
{
    /// <summary>Publishes one message. The returned count reports writes accepted by storage.</summary>
    ValueTask<ulong> PublishAsync<TMessage>(
        TMessage message,
        int tenantId,
        OutboxPublishOptions options = default,
        CancellationToken cancellationToken = default);

    /// <summary>Publishes a batch for one tenant, splitting it into configured storage chunks.</summary>
    ValueTask<ulong> PublishBatchAsync<TMessage>(
        IReadOnlyCollection<TMessage> messages,
        int tenantId,
        OutboxPublishOptions options = default,
        CancellationToken cancellationToken = default);

    /// <summary>Group by tenant and report each storage outcome in original input order.
    /// Stops after the first unsuccessful chunk. Caller cancellation propagates as an exception.</summary>
    ValueTask<OutboxPublishResult<TMessage>[]> PublishBatchDetailedAsync<TMessage>(
        IReadOnlyCollection<TMessage> messages,
        Func<TMessage, int> getTenantId,
        OutboxPublishOptions options = default,
        CancellationToken cancellationToken = default)
        => throw new NotSupportedException("This publisher does not support detailed publication.");
}
