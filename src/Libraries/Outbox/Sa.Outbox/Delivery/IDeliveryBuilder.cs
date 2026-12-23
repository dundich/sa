using System.Diagnostics.CodeAnalysis;

namespace Sa.Outbox.Delivery;


/// <summary>
/// Represents a builder for creating outbox deliveries.
/// </summary>
public partial interface IDeliveryBuilder
{
    // Preserve the explicit-id and convention-based call shapes together in the 0.23 rename.
    // The leading string or configuration delegate selects the overload.
#pragma warning disable RS0026
    /// <summary>
    /// Handles individual payloads using a fresh DI scope per message and the supplied group id.
    /// Defaults to one message without a batching window. Increase MaxBatchSize to fetch
    /// multiple messages and process them sequentially with independent outcomes.
    /// </summary>
    IDeliveryBuilder AddConsumer<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TConsumer, TMessage>(
        string consumerGroupId,
        Action<IServiceProvider, OutboxConsumerSettingsBuilder>? configure = null,
        Guid? jobId = null,
        string? configurationKey = null
    ) where TConsumer : class, IConsumer<TMessage>;

    /// <summary>
    /// Handles individual payloads using a fresh DI scope per message and a group id derived from the consumer type.
    /// Defaults to one message without a batching window. Increase MaxBatchSize to fetch
    /// multiple messages and process them sequentially with independent outcomes.
    /// </summary>
    IDeliveryBuilder AddConsumer<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TConsumer, TMessage>(
        Action<IServiceProvider, OutboxConsumerSettingsBuilder>? configure = null,
        Guid? jobId = null,
        string? configurationKey = null
    ) where TConsumer : class, IConsumer<TMessage>;

    /// <summary>
    /// Handles individual payloads using a shared thread-safe singleton and the supplied group id.
    /// Defaults to one message without a batching window. Increase MaxBatchSize to fetch
    /// multiple messages and process them sequentially with independent outcomes.
    /// </summary>
    IDeliveryBuilder AddConsumerSingleton<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TConsumer, TMessage>(
        string consumerGroupId,
        Action<IServiceProvider, OutboxConsumerSettingsBuilder>? configure = null,
        Guid? jobId = null,
        string? configurationKey = null
    ) where TConsumer : class, IConsumer<TMessage>;

    /// <summary>
    /// Handles individual payloads using a shared thread-safe singleton and a group id derived from the consumer type.
    /// Defaults to one message without a batching window. Increase MaxBatchSize to fetch
    /// multiple messages and process them sequentially with independent outcomes.
    /// </summary>
    IDeliveryBuilder AddConsumerSingleton<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TConsumer, TMessage>(
        Action<IServiceProvider, OutboxConsumerSettingsBuilder>? configure = null,
        Guid? jobId = null,
        string? configurationKey = null
    ) where TConsumer : class, IConsumer<TMessage>;

    /// <summary>
    /// Adds scoped batch delivery for the specified consumer and message type.
    /// </summary>
    /// <typeparam name="TConsumer">The type of consumer.</typeparam>
    /// <typeparam name="TMessage">The type of message.</typeparam>
    /// <param name="consumerGroupId">
    /// Group identity for consuming. It is used verbatim (never rewritten), so it must contain only
    /// lowercase ASCII letters, digits and underscores; a value such as <c>es-group</c> is rejected
    /// rather than silently collapsed into <c>es_group</c>.
    /// </param>
    /// <param name="configure">Runs once per group with the root provider when the manager is first resolved.
    /// Registration fixes the provider key, group id and consumer lifetime.</param>
    /// <param name="jobId">An optional job identifier to bind this delivery to a specific scheduled job.</param>
    /// <param name="configurationKey">
    /// An optional configuration section name to bind this group's settings from. When supplied,
    /// non-null values from that section override <c>OutboxDefaults</c>; when absent, the
    /// <c>Outbox:DeliveryGroups:{group}</c> convention applies (see
    /// <see cref="OutboxDeliveryConfiguration"/>), and an explicit empty string opts the group out.
    /// The <paramref name="configure"/> callback still has the final word.
    /// </param>
    /// <returns>The delivery builder instance.</returns>
    /// <exception cref="ArgumentException"><paramref name="consumerGroupId"/> is blank or contains a
    /// character outside <c>[a-z0-9_]</c>.</exception>
    IDeliveryBuilder AddBatchConsumer<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TConsumer, TMessage>(
        string consumerGroupId,
        Action<IServiceProvider, OutboxConsumerSettingsBuilder>? configure = null,
        Guid? jobId = null,
        string? configurationKey = null
    ) where TConsumer : class, IBatchConsumer<TMessage>;

    /// <summary>
    /// Adds scoped batch delivery for the specified consumer and message type without an explicit consumer group ID.
    /// A default group name is derived from <typeparamref name="TConsumer"/> using the configured naming strategy.
    /// </summary>
    /// <remarks>
    /// The derived name is an identity and is used verbatim, exactly like an explicit
    /// <c>consumerGroupId</c>: the configured <see cref="IConsumerGroupNamingStrategy"/> must return
    /// only lowercase ASCII letters, digits and underscores.
    /// </remarks>
    /// <typeparam name="TConsumer">The type of consumer.</typeparam>
    /// <typeparam name="TMessage">The type of message.</typeparam>
    /// <param name="configure">Runs once per group with the root provider when the manager is first resolved.
    /// Registration fixes the provider key, group id and consumer lifetime.</param>
    /// <param name="jobId">An optional job identifier to bind this delivery to a specific scheduled job.</param>
    /// <param name="configurationKey">
    /// An optional configuration section name to bind this group's settings from. When absent, the
    /// <c>Outbox:DeliveryGroups:{group}</c> convention applies (see
    /// <see cref="OutboxDeliveryConfiguration"/>); an explicit empty string opts the group out.
    /// The <paramref name="configure"/> callback still has the final word.
    /// </param>
    /// <returns>The delivery builder instance.</returns>
    /// <exception cref="ArgumentException">The naming strategy returned a blank name or one containing
    /// a character outside <c>[a-z0-9_]</c>.</exception>
    IDeliveryBuilder AddBatchConsumer<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TConsumer, TMessage>(
        Action<IServiceProvider, OutboxConsumerSettingsBuilder>? configure = null,
        Guid? jobId = null,
        string? configurationKey = null
    ) where TConsumer : class, IBatchConsumer<TMessage>;

    /// <summary>
    /// Adds singleton batch delivery for the specified consumer and message type with an explicit consumer group ID.
    /// </summary>
    /// <typeparam name="TConsumer">The type of consumer.</typeparam>
    /// <typeparam name="TMessage">The type of message.</typeparam>
    /// <param name="consumerGroupId">
    /// Group identity for consuming. It is used verbatim (never rewritten), so it must contain only
    /// lowercase ASCII letters, digits and underscores; a value such as <c>es-group</c> is rejected
    /// rather than silently collapsed into <c>es_group</c>.
    /// </param>
    /// <param name="configure">Runs once per group with the root provider when the manager is first resolved.
    /// Registration fixes the provider key, group id and consumer lifetime.</param>
    /// <param name="jobId">An optional job identifier to bind this delivery to a specific scheduled job.</param>
    /// <param name="configurationKey">
    /// An optional configuration section name to bind this group's settings from. When supplied,
    /// non-null values from that section override <c>OutboxDefaults</c>; when absent, the
    /// <c>Outbox:DeliveryGroups:{group}</c> convention applies (see
    /// <see cref="OutboxDeliveryConfiguration"/>), and an explicit empty string opts the group out.
    /// The <paramref name="configure"/> callback still has the final word.
    /// </param>
    /// <returns>The delivery builder instance.</returns>
    /// <exception cref="ArgumentException"><paramref name="consumerGroupId"/> is blank or contains a
    /// character outside <c>[a-z0-9_]</c>.</exception>
    IDeliveryBuilder AddBatchConsumerSingleton<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TConsumer, TMessage>(
        string consumerGroupId,
        Action<IServiceProvider, OutboxConsumerSettingsBuilder>? configure = null,
        Guid? jobId = null,
        string? configurationKey = null
    ) where TConsumer : class, IBatchConsumer<TMessage>;

    /// <summary>
    /// Adds singleton batch delivery for the specified consumer and message type without an explicit consumer group ID.
    /// A default group name is derived from <typeparamref name="TConsumer"/> using the configured naming strategy.
    /// </summary>
    /// <remarks>
    /// The derived name is an identity and is used verbatim, exactly like an explicit
    /// <c>consumerGroupId</c>: the configured <see cref="IConsumerGroupNamingStrategy"/> must return
    /// only lowercase ASCII letters, digits and underscores.
    /// </remarks>
    /// <typeparam name="TConsumer">The type of consumer.</typeparam>
    /// <typeparam name="TMessage">The type of message.</typeparam>
    /// <param name="configure">Runs once per group with the root provider when the manager is first resolved.
    /// Registration fixes the provider key, group id and consumer lifetime.</param>
    /// <param name="jobId">An optional job identifier to bind this delivery to a specific scheduled job.</param>
    /// <param name="configurationKey">
    /// An optional configuration section name to bind this group's settings from. When absent, the
    /// <c>Outbox:DeliveryGroups:{group}</c> convention applies (see
    /// <see cref="OutboxDeliveryConfiguration"/>); an explicit empty string opts the group out.
    /// The <paramref name="configure"/> callback still has the final word.
    /// </param>
    /// <returns>The delivery builder instance.</returns>
    /// <exception cref="ArgumentException">The naming strategy returned a blank name or one containing
    /// a character outside <c>[a-z0-9_]</c>.</exception>
    IDeliveryBuilder AddBatchConsumerSingleton<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TConsumer, TMessage>(
        Action<IServiceProvider, OutboxConsumerSettingsBuilder>? configure = null,
        Guid? jobId = null,
        string? configurationKey = null
    ) where TConsumer : class, IBatchConsumer<TMessage>;

#pragma warning restore RS0026

    /// <summary>
    /// Sets the default naming strategy used to derive consumer group names when no explicit <c>consumerGroupId</c> is provided.
    /// </summary>
    /// <remarks>
    /// The strategy's name is an identity, not a label: it is used verbatim, so it must contain only
    /// lowercase ASCII letters, digits and underscores. The check runs when a name is derived (the
    /// <c>AddBatchConsumerSingleton</c> overloads without an id and <c>GetConsumerGroupName</c>), so a strategy that
    /// returns <c>Orders-V2</c> fails registration with <see cref="ArgumentException"/> instead of
    /// being rewritten to <c>orders_v2</c>.
    /// </remarks>
    /// <param name="strategy">The naming strategy implementation to use.</param>
    /// <returns>The delivery builder instance.</returns>
    IDeliveryBuilder ConfigureDefaultNamingStrategy(IConsumerGroupNamingStrategy strategy);
}
