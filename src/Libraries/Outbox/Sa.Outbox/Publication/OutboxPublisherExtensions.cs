namespace Sa.Outbox.Publication;

// The overloads provide positional cancellation and typed tenant inference for the new 0.23 API.
#pragma warning disable RS0026

/// <summary>Convenience overloads and tenant grouping for outbox publication.</summary>
public static class OutboxPublisherExtensions
{
    /// <summary>Report storage outcomes for a single tenant.</summary>
    public static ValueTask<OutboxPublishResult<TMessage>[]> PublishBatchDetailedAsync<TMessage>(
        this IOutboxMessagePublisher publisher, IReadOnlyCollection<TMessage> messages,
        int tenantId, OutboxPublishOptions options = default, CancellationToken cancellationToken = default)
        => publisher.PublishBatchDetailedAsync(messages, _ => tenantId, options, cancellationToken);

    /// <summary>Report storage outcomes for one tenant with positional cancellation.</summary>
    public static ValueTask<OutboxPublishResult<TMessage>[]> PublishBatchDetailedAsync<TMessage>(
        this IOutboxMessagePublisher publisher, IReadOnlyCollection<TMessage> messages,
        int tenantId, CancellationToken cancellationToken)
        => publisher.PublishBatchDetailedAsync(messages, tenantId, default, cancellationToken);

    /// <summary>Report storage outcomes using the message tenant.</summary>
    public static ValueTask<OutboxPublishResult<TMessage>[]> PublishBatchDetailedAsync<TMessage>(
        this IOutboxMessagePublisher publisher, IReadOnlyCollection<TMessage> messages,
        OutboxPublishOptions options = default, CancellationToken cancellationToken = default)
        where TMessage : IOutboxPublishable
        => publisher.PublishBatchDetailedAsync(messages, static message => message.GetTenantId(), options, cancellationToken);

    /// <summary>Resolve tenants and report storage outcomes with positional cancellation.</summary>
    public static ValueTask<OutboxPublishResult<TMessage>[]> PublishBatchDetailedAsync<TMessage>(
        this IOutboxMessagePublisher publisher, IReadOnlyCollection<TMessage> messages,
        Func<TMessage, int> getTenantId, CancellationToken cancellationToken)
        => publisher.PublishBatchDetailedAsync(messages, getTenantId, default, cancellationToken);

    /// <summary>Report message tenant outcomes with positional cancellation.</summary>
    public static ValueTask<OutboxPublishResult<TMessage>[]> PublishBatchDetailedAsync<TMessage>(
        this IOutboxMessagePublisher publisher, IReadOnlyCollection<TMessage> messages,
        CancellationToken cancellationToken) where TMessage : IOutboxPublishable
        => publisher.PublishBatchDetailedAsync(messages, default(OutboxPublishOptions), cancellationToken);

    /// <summary>
    /// Publishes a collection of messages without a publish context (auto-commit).
    /// </summary>
    /// <typeparam name="TMessage">The type of the messages to be published.</typeparam>
    /// <param name="publisher">The publisher.</param>
    /// <param name="messages">A collection of messages to be published.</param>
    /// <param name="tenantId">The tenant the messages belong to.</param>
    /// <param name="cancellationToken">A token to monitor for cancellation requests.</param>
    /// <returns>A <c>ValueTask&lt;ulong&gt;</c> with the number of successfully published messages.</returns>
    public static ValueTask<ulong> PublishBatchAsync<TMessage>(
        this IOutboxMessagePublisher publisher,
        IReadOnlyCollection<TMessage> messages,
        int tenantId,
        CancellationToken cancellationToken = default)
            => publisher.PublishBatchAsync(messages, tenantId, options: default, cancellationToken);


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
    public static async ValueTask<ulong> PublishBatchAsync<TMessage>(
        this IOutboxMessagePublisher publisher,
        IReadOnlyCollection<TMessage> messages,
        Func<TMessage, int> getTenantId,
        OutboxPublishOptions options,
        CancellationToken cancellationToken = default)
    {
        var groups = TenantBatches<TMessage>.Split(messages, getTenantId, cancellationToken, out int tenantId);
        if (groups is null)
            return await publisher.PublishBatchAsync(messages, tenantId, options, cancellationToken);

        ulong totals = 0;
        foreach (var group in groups)
        {
            try
            {
                totals += await publisher.PublishBatchAsync(group.Messages, group.TenantId, options, cancellationToken);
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
    public static ValueTask<ulong> PublishBatchAsync<TMessage>(
        this IOutboxMessagePublisher publisher,
        IReadOnlyCollection<TMessage> messages,
        Func<TMessage, int> getTenantId,
        CancellationToken cancellationToken = default)
            => publisher.PublishBatchAsync(messages, getTenantId, options: default, cancellationToken);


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
    public static ValueTask<ulong> PublishBatchAsync<TMessage>(
        this IOutboxMessagePublisher publisher,
        IReadOnlyCollection<TMessage> messages,
        OutboxPublishOptions options,
        CancellationToken cancellationToken = default)
            where TMessage : IOutboxPublishable
        => publisher.PublishBatchAsync(messages, static message => message.GetTenantId(), options, cancellationToken);


    /// <summary>
    /// Publishes messages grouped by tenant, deriving each tenant ID from
    /// <see cref="IOutboxPublishable.GetTenantId"/> (no publish context).
    /// </summary>
    public static ValueTask<ulong> PublishBatchAsync<TMessage>(
        this IOutboxMessagePublisher publisher,
        IReadOnlyCollection<TMessage> messages,
        CancellationToken cancellationToken = default)
            where TMessage : IOutboxPublishable
                => publisher.PublishBatchAsync(messages, options: default, cancellationToken);


    /// <summary>
    /// Publishes a single message for a specific tenant.
    /// </summary>
    /// <returns>A <c>ValueTask&lt;ulong&gt;</c> with the number of successfully published messages (always 1 on success).</returns>
    public static ValueTask<ulong> PublishAsync<TMessage>(
        this IOutboxMessagePublisher publisher,
        TMessage message,
        int tenantId,
        CancellationToken cancellationToken = default)
            => publisher.PublishAsync(message, tenantId, options: default, cancellationToken);


    /// <summary>
    /// Publishes a single message with a publish context, deriving the tenant ID from
    /// <see cref="IOutboxPublishable.GetTenantId"/>.
    /// </summary>
    public static ValueTask<ulong> PublishAsync<TMessage>(
        this IOutboxMessagePublisher publisher,
        TMessage message,
        OutboxPublishOptions options,
        CancellationToken cancellationToken = default)
            where TMessage : IOutboxPublishable
                => publisher.PublishAsync(message, message.GetTenantId(), options, cancellationToken);


    /// <summary>
    /// Publishes a single message, deriving the tenant ID from <see cref="IOutboxPublishable.GetTenantId"/>.
    /// </summary>
    public static ValueTask<ulong> PublishAsync<TMessage>(
        this IOutboxMessagePublisher publisher,
        TMessage message,
        CancellationToken cancellationToken = default)
            where TMessage : IOutboxPublishable
                => publisher.PublishAsync(message, message.GetTenantId(), options: default, cancellationToken);
}
