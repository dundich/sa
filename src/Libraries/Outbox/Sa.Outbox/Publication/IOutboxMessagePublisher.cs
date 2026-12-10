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
/// A storage failure surfaces as <see cref="Sa.Outbox.Exceptions.OutboxPublishException"/>, which
/// carries the messages of the failing chunk and how many had already been accepted. The failed
/// chunk is not rolled back by the core: a publish larger than <c>MaxBatchSize</c> keeps the chunks
/// accepted before it, and a provider that writes before doing its own bookkeeping (Redis) may
/// already have stored part of the reported chunk. Retry is therefore at-least-once and must be
/// idempotent on the payload id. Inside a caller-supplied publish context (for example a database
/// transaction) nothing is committed until the caller commits, so <c>Sent</c> counts accepted, not
/// committed, messages. Cancellation, argument errors and unsupported contexts are not wrapped and
/// reach the caller unchanged; every other exception is treated as a storage failure.
/// </para>
/// </remarks>
public interface IOutboxMessagePublisher
{
    /// <summary>
    /// Publishes a collection of messages, optionally enlisting the writes into a
    /// provider-specific publish context (for example, an external database transaction).
    /// </summary>
    /// <typeparam name="TMessage">The type of the messages to be published.</typeparam>
    /// <param name="messages">A collection of messages to be published.</param>
    /// <param name="tenantId">The tenant the messages belong to.</param>
    /// <param name="context">
    /// An opaque provider-specific context. <c>null</c> for the default (auto-commit) behavior.
    /// Out of the box only the PostgreSQL provider interprets it
    /// (see <c>PgOutboxPublishExtensions</c>); a provider that does not support contexts throws
    /// <see cref="NotSupportedException"/> when one is supplied.
    /// </param>
    /// <param name="cancellationToken">A token to monitor for cancellation requests.</param>
    /// <returns>A <c>ValueTask&lt;ulong&gt;</c> with the number of successfully published messages.</returns>
    ValueTask<ulong> Publish<TMessage>(
        IReadOnlyCollection<TMessage> messages,
        int tenantId,
        object? context,
        CancellationToken cancellationToken = default);


    /// <summary>
    /// Publishes a collection of messages without a publish context (auto-commit).
    /// </summary>
    /// <typeparam name="TMessage">The type of the messages to be published.</typeparam>
    /// <param name="messages">A collection of messages to be published.</param>
    /// <param name="tenantId">The tenant the messages belong to.</param>
    /// <param name="cancellationToken">A token to monitor for cancellation requests.</param>
    /// <returns>A <c>ValueTask&lt;ulong&gt;</c> with the number of successfully published messages.</returns>
    ValueTask<ulong> Publish<TMessage>(
        IReadOnlyCollection<TMessage> messages,
        int tenantId,
        CancellationToken cancellationToken = default)
            => Publish(messages, tenantId, context: null, cancellationToken);


    /// <summary>
    /// Publishes messages grouped by tenant using a caller-supplied tenant ID resolver.
    /// Messages are automatically partitioned by tenant before publishing.
    /// </summary>
    /// <remarks>
    /// Each tenant is published as its own call, so a failure in a later group must not lose the
    /// count of the groups already accepted: the thrown
    /// <see cref="Sa.Outbox.Exceptions.OutboxPublishException.Sent"/> carries the messages published
    /// by every earlier tenant plus those accepted before the failing chunk.
    /// </remarks>
    async ValueTask<ulong> Publish<TMessage>(
        IReadOnlyCollection<TMessage> messages,
        Func<TMessage, int> getTenantId,
        object? context,
        CancellationToken cancellationToken = default)
    {
        ulong totals = 0;
        foreach (IGrouping<int, TMessage> group in messages.ToLookup(getTenantId))
        {
            try
            {
                totals += await Publish<TMessage>([.. group], group.Key, context, cancellationToken);
            }
            catch (Sa.Outbox.Exceptions.OutboxPublishException ex) when (totals > 0)
            {
                throw ex.WithAcceptedBefore(totals + ex.Sent);
            }
        }

        return totals;
    }


    /// <summary>
    /// Publishes messages grouped by tenant (no publish context).
    /// </summary>
    ValueTask<ulong> Publish<TMessage>(
        IReadOnlyCollection<TMessage> messages,
        Func<TMessage, int> getTenantId,
        CancellationToken cancellationToken = default)
            => Publish(messages, getTenantId, context: null, cancellationToken);


    /// <summary>
    /// Publishes messages grouped by tenant, deriving each tenant ID from
    /// <see cref="IOutboxPublishable.GetTenantId"/>.
    /// </summary>
    /// <remarks>
    /// Each tenant is published as its own call, so a failure in a later group must not lose the
    /// count of the groups already accepted: the thrown
    /// <see cref="Sa.Outbox.Exceptions.OutboxPublishException.Sent"/> carries the messages published
    /// by every earlier tenant plus those accepted before the failing chunk.
    /// </remarks>
    async ValueTask<ulong> Publish<TMessage>(
        IReadOnlyCollection<TMessage> messages,
        object? context,
        CancellationToken cancellationToken = default)
            where TMessage : IOutboxPublishable
    {
        ulong totals = 0;
        foreach (var group in messages.ToLookup(m => m.GetTenantId()))
        {
            try
            {
                totals += await Publish<TMessage>([.. group], group.Key, context, cancellationToken);
            }
            catch (Sa.Outbox.Exceptions.OutboxPublishException ex) when (totals > 0)
            {
                throw ex.WithAcceptedBefore(totals + ex.Sent);
            }
        }

        return totals;
    }


    /// <summary>
    /// Publishes messages grouped by tenant, deriving each tenant ID from
    /// <see cref="IOutboxPublishable.GetTenantId"/> (no publish context).
    /// </summary>
    ValueTask<ulong> Publish<TMessage>(
        IReadOnlyCollection<TMessage> messages,
        CancellationToken cancellationToken = default)
            where TMessage : IOutboxPublishable
                => Publish(messages, context: null, cancellationToken);


    /// <summary>
    /// Publishes a single message for a specific tenant with a publish context.
    /// </summary>
    ValueTask<ulong> PublishSingle<TMessage>(
        TMessage message,
        int tenantId,
        object? context,
        CancellationToken cancellationToken = default)
            => Publish<TMessage>([message], tenantId, context, cancellationToken);


    /// <summary>
    /// Publishes a single message for a specific tenant.
    /// </summary>
    /// <returns>A <c>ValueTask&lt;ulong&gt;</c> with the number of successfully published messages (always 1 on success).</returns>
    ValueTask<ulong> PublishSingle<TMessage>(
        TMessage message,
        int tenantId,
        CancellationToken cancellationToken = default)
            => PublishSingle(message, tenantId, context: null, cancellationToken);


    /// <summary>
    /// Publishes a single message for a specific tenant with an explicit trace id.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The name is distinct from <see cref="PublishSingle{TMessage}(TMessage, int, object?, CancellationToken)"/>
    /// on purpose: an overload that only swaps the opaque <c>object?</c> context for a
    /// <see cref="Guid"/> would make a call with <see langword="default"/> in the third position
    /// ambiguous and would silently rebind a <see cref="Guid"/> previously passed as a context.
    /// </para>
    /// <para>
    /// <paramref name="traceId"/> is the per-message correlation id stored next to the payload and
    /// surfaced as <see cref="IOutboxContext.TraceId"/> during delivery. A non-empty value wins over
    /// the message metadata resolver and over <see cref="IOutboxPublishable.GetTraceId"/>;
    /// <see cref="Guid.Empty"/> means "not supplied" and falls back to them, then to a generated v7
    /// id. The generated id is not returned by this method, so a caller that needs to look the
    /// message up later must pass its own.
    /// </para>
    /// <para>
    /// This method takes no publish context. Inside a provider transaction, supply the id from the
    /// message instead (<see cref="IOutboxPublishable.GetTraceId"/> or <c>AddMetadataWithTraceId</c>),
    /// because the transaction overloads have no trace parameter.
    /// </para>
    /// <para>
    /// A publisher written before this member existed cannot store the id; the default
    /// implementation throws <see cref="NotSupportedException"/> instead of silently dropping it.
    /// </para>
    /// </remarks>
    /// <param name="message">The message to publish.</param>
    /// <param name="tenantId">The tenant the message belongs to.</param>
    /// <param name="traceId">The caller-supplied trace id, or <see cref="Guid.Empty"/> to derive it from the message.</param>
    /// <param name="cancellationToken">A token to monitor for cancellation requests.</param>
    /// <returns>A <c>ValueTask&lt;ulong&gt;</c> with the number of successfully published messages (always 1 on success).</returns>
    /// <exception cref="NotSupportedException">The publisher implementation does not support an explicit trace id.</exception>
    ValueTask<ulong> PublishSingleWithTrace<TMessage>(
        TMessage message,
        int tenantId,
        Guid traceId,
        CancellationToken cancellationToken = default)
    {
        // Ignoring the id here would make a later GetByTraceIdAsync miss the message the caller
        // believed it had tagged, so a publisher that predates this member must fail loudly.
        throw new NotSupportedException(
            $"{GetType().FullName} does not support an explicit trace id on PublishSingleWithTrace. "
            + "Update to a publisher version that implements it, or supply the trace id from the "
            + "message (IOutboxPublishable.GetTraceId or AddMetadataWithTraceId).");
    }


    /// <summary>
    /// Publishes a single message with a publish context, deriving the tenant ID from
    /// <see cref="IOutboxPublishable.GetTenantId"/>.
    /// </summary>
    ValueTask<ulong> PublishSingle<TMessage>(
        TMessage message,
        object? context,
        CancellationToken cancellationToken = default)
            where TMessage : IOutboxPublishable
                => PublishSingle(message, message.GetTenantId(), context, cancellationToken);


    /// <summary>
    /// Publishes a single message, deriving the tenant ID from <see cref="IOutboxPublishable.GetTenantId"/>.
    /// </summary>
    ValueTask<ulong> PublishSingle<TMessage>(
        TMessage message,
        CancellationToken cancellationToken = default)
            where TMessage : IOutboxPublishable
                => PublishSingle(message, message.GetTenantId(), context: null, cancellationToken);
}
