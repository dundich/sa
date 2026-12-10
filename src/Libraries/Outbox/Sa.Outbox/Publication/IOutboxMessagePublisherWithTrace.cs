namespace Sa.Outbox.Publication;

/// <summary>
/// Optional publisher capability: publishing a single message with an explicit trace id.
/// </summary>
/// <remarks>
/// <para>
/// Kept out of <see cref="IOutboxMessagePublisher"/> so a publisher that cannot store the id does not
/// break the base contract: resolve this interface only when the call site needs the explicit id,
/// and fall back to message metadata (<see cref="IOutboxPublishable.GetTraceId"/> or
/// <c>AddMetadataWithTraceId</c>) otherwise.
/// </para>
/// <para>
/// The built-in publisher implements this interface; a third-party publisher written against an
/// earlier version does not, and is still a valid <see cref="IOutboxMessagePublisher"/>.
/// </para>
/// </remarks>
public interface IOutboxMessagePublisherWithTrace : IOutboxMessagePublisher
{
    /// <summary>
    /// Publishes a single message for a specific tenant with an explicit trace id.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <paramref name="traceId"/> is the per-message correlation id stored next to the payload and
    /// surfaced as <see cref="IOutboxContext.TraceId"/> during delivery. A non-empty value wins over
    /// the message metadata resolver and over <see cref="IOutboxPublishable.GetTraceId"/>;
    /// <see cref="Guid.Empty"/> means "not supplied" and falls back to them, then to the ambient
    /// activity, then to a generated v7 id. The generated id is not returned by this method, so a
    /// caller that needs to look the message up later must pass its own.
    /// </para>
    /// <para>
    /// This method takes no publish context. Inside a provider transaction, supply the id from the
    /// message instead (<see cref="IOutboxPublishable.GetTraceId"/> or <c>AddMetadataWithTraceId</c>),
    /// because the transaction overloads have no trace parameter.
    /// </para>
    /// </remarks>
    /// <param name="message">The message to publish.</param>
    /// <param name="tenantId">The tenant the message belongs to.</param>
    /// <param name="traceId">The caller-supplied trace id, or <see cref="Guid.Empty"/> to derive it from the message.</param>
    /// <param name="cancellationToken">A token to monitor for cancellation requests.</param>
    /// <returns>A <c>ValueTask&lt;ulong&gt;</c> with the number of successfully published messages (always 1 on success).</returns>
    ValueTask<ulong> PublishSingleWithTrace<TMessage>(
        TMessage message,
        int tenantId,
        Guid traceId,
        CancellationToken cancellationToken = default);
}
