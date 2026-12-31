using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Sa.Extensions;
using Sa.Outbox.Delivery.Job;
using System.Diagnostics.CodeAnalysis;

namespace Sa.Outbox.Delivery;

internal sealed class DeliveryBuilder(IServiceCollection services, string scopeKey) : IDeliveryBuilder
{

    private IConsumerGroupNamingStrategy _defaultNamingStrategy = new DefaultConsumerGroupNamingStrategy();

    private HashSet<string>? _pendingHandlers;

    internal ConsumerHandlerBuilder<TInput> BeginHandler<TMessage, TInput>(
        string groupId, bool single, Guid? jobId, string? configurationKey,
        Action<IServiceCollection, OutboxGroupKey, ConsumerHandler<TInput>> register)
    {
        EnsureValidConsumerGroupId(groupId);
        var key = new OutboxGroupKey(scopeKey, groupId);
        _pendingHandlers ??= [];
        if (!_pendingHandlers.Add(groupId))
            throw new InvalidOperationException($"Consumer group '{key}' already has a pending handler.");

        return new ConsumerHandlerBuilder<TInput>((handler, dependencies, configure) =>
        {
            // The keyed adapter is shared. Only its invocation owns a dependency scope.
            if (handler.WithContext)
            {
                if (!single)
                    throw new InvalidOperationException("RunWithContext requires AddConsumer. Batch handlers already receive message contexts via Run.");
                services.AddKeyedSingleton<ContextConsumer<TInput>>(key, (sp, _) => new ContextConsumer<TInput>(sp, handler));
            }
            else
            {
                register(services, key, handler);
            }

            services.ScheduleDelivery<TMessage>(key, single, true, configure, jobId, configurationKey);
            if (dependencies.Length != 0)
                services.AddSingleton(new HandlerDependencies(typeof(TInput), dependencies));
            _pendingHandlers.Remove(groupId);
            return this;
        });
    }

    internal IDeliveryBuilder AddReader<TMessage>(string consumerGroupId,
        Action<IServiceProvider, OutboxConsumerSettingsBuilder>? configure, string? configurationKey)
    {
        EnsureValidConsumerGroupId(consumerGroupId);
        var key = new OutboxGroupKey(scopeKey, consumerGroupId);
        services.RegisterGroup<TMessage>(key, false, true, configure, configurationKey, manual: true);
        services.AddKeyedSingleton<IOutboxReader<TMessage>>(key, (sp, _) => new OutboxReader<TMessage>(sp, key));
        if (scopeKey == OutboxScope.DefaultKey)
        {
            services.TryAddSingleton<IOutboxReader<TMessage>>(sp =>
            {
                if (sp.GetServices<DeliveryGroupSettingsRegistration>().Any(r => r.Manual
                    && r.ProviderKey == scopeKey && r.MessageType == typeof(TMessage) && r.ConsumerGroupId != consumerGroupId))
                {
                    throw new InvalidOperationException("Multiple manual groups exist. Resolve the reader by OutboxGroupKey.");
                }
                return sp.GetRequiredKeyedService<IOutboxReader<TMessage>>(key);
            });
        }
        return this;
    }

    internal void ValidateHandlers()
    {
        if (_pendingHandlers is { Count: > 0 })
            throw new InvalidOperationException($"Missing Run() or RunWithContext() for consumer group(s) in '{scopeKey}': {string.Join(", ", _pendingHandlers)}.");
    }

    public IDeliveryBuilder AddConsumer<
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TConsumer, TMessage>(
        string consumerGroupId,
        Action<IServiceProvider, OutboxConsumerSettingsBuilder>? configure = null,
        Guid? jobId = null,
        string? configurationKey = null)
            where TConsumer : class, IConsumer<TMessage>
    {
        EnsureValidConsumerGroupId(consumerGroupId);
        services.AddDeliveryJob<TConsumer, TMessage, IConsumer<TMessage>>(consumerGroupId, false, configure, jobId, scopeKey, configurationKey);
        return this;
    }

    public IDeliveryBuilder AddConsumer<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TConsumer, TMessage>
        (Action<IServiceProvider, OutboxConsumerSettingsBuilder>? configure = null, Guid? jobId = null, string? configurationKey = null)
          where TConsumer : class, IConsumer<TMessage>
    {
        return AddConsumer<TConsumer, TMessage>(GetConsumerGroupName<TConsumer>(), configure, jobId, configurationKey);
    }

    public IDeliveryBuilder AddConsumerSingleton<
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TConsumer, TMessage>(
        string consumerGroupId,
        Action<IServiceProvider, OutboxConsumerSettingsBuilder>? configure = null,
        Guid? jobId = null,
        string? configurationKey = null)
            where TConsumer : class, IConsumer<TMessage>
    {
        EnsureValidConsumerGroupId(consumerGroupId);
        services.AddDeliveryJob<TConsumer, TMessage, IConsumer<TMessage>>(consumerGroupId, true, configure, jobId, scopeKey, configurationKey);
        return this;
    }

    public IDeliveryBuilder AddConsumerSingleton<
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TConsumer, TMessage>(
        Action<IServiceProvider, OutboxConsumerSettingsBuilder>? configure = null, Guid? jobId = null, string? configurationKey = null)
          where TConsumer : class, IConsumer<TMessage>
    {
        return AddConsumerSingleton<TConsumer, TMessage>(GetConsumerGroupName<TConsumer>(), configure, jobId, configurationKey);
    }

    public IDeliveryBuilder AddBatchConsumer<
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TConsumer, TMessage>(
        string consumerGroupId,
        Action<IServiceProvider, OutboxConsumerSettingsBuilder>? configure = null,
        Guid? jobId = null,
        string? configurationKey = null)
            where TConsumer : class, IBatchConsumer<TMessage>
    {
        EnsureValidConsumerGroupId(consumerGroupId);
        services.AddDeliveryJob<TConsumer, TMessage, IBatchConsumer<TMessage>>(consumerGroupId, false, configure, jobId, scopeKey, configurationKey);
        return this;
    }

    public IDeliveryBuilder AddBatchConsumer<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TConsumer, TMessage>
        (Action<IServiceProvider, OutboxConsumerSettingsBuilder>? configure = null, Guid? jobId = null, string? configurationKey = null)
          where TConsumer : class, IBatchConsumer<TMessage>
    {
        return AddBatchConsumer<TConsumer, TMessage>(GetConsumerGroupName<TConsumer>(), configure, jobId, configurationKey);
    }

    public IDeliveryBuilder AddBatchConsumerSingleton<
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TConsumer, TMessage>(
        string consumerGroupId,
        Action<IServiceProvider, OutboxConsumerSettingsBuilder>? configure = null,
        Guid? jobId = null,
        string? configurationKey = null)
            where TConsumer : class, IBatchConsumer<TMessage>
    {
        EnsureValidConsumerGroupId(consumerGroupId);
        services.AddDeliveryJob<TConsumer, TMessage, IBatchConsumer<TMessage>>(consumerGroupId, true, configure, jobId, scopeKey, configurationKey);
        return this;
    }

    public IDeliveryBuilder AddBatchConsumerSingleton<
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TConsumer, TMessage>(
        Action<IServiceProvider, OutboxConsumerSettingsBuilder>? configure = null, Guid? jobId = null, string? configurationKey = null)
          where TConsumer : class, IBatchConsumer<TMessage>
    {
        return AddBatchConsumerSingleton<TConsumer, TMessage>(GetConsumerGroupName<TConsumer>(), configure, jobId, configurationKey);
    }

    public IDeliveryBuilder AddDeliveryBatching<
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TImplementation>()
        where TImplementation : class, IDeliveryBatcher
    {
        services
            .RemoveAll<IDeliveryBatcher>()
            .TryAddSingleton<IDeliveryBatcher, TImplementation>();
        return this;
    }

    /// <summary>
    /// Derives the group name for <typeparamref name="TConsumer"/> from the configured naming
    /// strategy, validating it with the same rule as an explicit <c>consumerGroupId</c>.
    /// </summary>
    /// <remarks>
    /// A strategy is a source of identity too: the name it returns is used verbatim as the consumer's
    /// DI key, the settings key, the job name and part of the PostgreSQL partition name. Validating
    /// here keeps the error attributable to the strategy instead of surfacing from the
    /// <c>AddBatchConsumerSingleton</c> overload that received the derived name.
    /// </remarks>
    /// <exception cref="ArgumentException">The strategy returned a blank name or one containing a
    /// character outside <c>[a-z0-9_]</c>.</exception>
    public string GetConsumerGroupName<TConsumer>()
        => EnsureValidConsumerGroupId(
            _defaultNamingStrategy.GetConsumerGroupName<TConsumer>(),
            source: "the configured IConsumerGroupNamingStrategy");

    public IDeliveryBuilder ConfigureDefaultNamingStrategy(IConsumerGroupNamingStrategy strategy)
    {
        _defaultNamingStrategy = strategy ?? throw new ArgumentNullException(nameof(strategy));
        return this;
    }

    sealed class DefaultConsumerGroupNamingStrategy : IConsumerGroupNamingStrategy
    {
        string IConsumerGroupNamingStrategy.GetConsumerGroupName<TConsumer>()
            => $"cg_{(typeof(TConsumer).FullName ?? typeof(TConsumer).Name).GetMurmurHash3()}";
    }

    /// <summary>
    /// Rejects a consumer group id that is not already a canonical key instead of silently rewriting
    /// it. The id is an identity used verbatim as the consumer's DI key, the settings-registry key,
    /// the job name and part of the PostgreSQL partition name; sanitising it (<c>es-group</c> and
    /// <c>es_group</c> both became <c>es_group</c>, <c>ES_GROUP</c> became <c>es_group</c>) made two
    /// distinct registrations collapse into one, so the caller now gets a loud error.
    /// </summary>
    /// <param name="consumerGroupId">The id supplied to <c>AddBatchConsumerSingleton</c>, or returned by an
    /// <see cref="IConsumerGroupNamingStrategy"/>.</param>
    /// <param name="source">
    /// Who supplied the id when it is not the caller of <c>AddBatchConsumerSingleton</c> — named in the error so a
    /// naming strategy can be recognised as the origin.
    /// </param>
    /// <returns>The id, unchanged.</returns>
    /// <exception cref="ArgumentException">The id is blank or contains a character outside
    /// <c>[a-z0-9_]</c>.</exception>
    internal static string EnsureValidConsumerGroupId(string? consumerGroupId, string? source = null)
    {
        // The source is appended to both errors: a blank id returned by a naming strategy is exactly
        // the case where `consumerGroupId` names something the caller never passed, and blaming it
        // would hide the real origin (the check used to run before `source` was ever mentioned).
        string suppliedBy = source is null ? string.Empty : $" The id was supplied by {source}.";

        if (string.IsNullOrWhiteSpace(consumerGroupId))
        {
            throw new ArgumentException(
                "Consumer group id must not be null, empty or whitespace. A group id is used " +
                "verbatim as the consumer's DI key, the settings key, the job name and part of " +
                "the PostgreSQL partition name." + suppliedBy,
                nameof(consumerGroupId));
        }

        foreach (char c in consumerGroupId)
        {
            if (c is (>= 'a' and <= 'z') or (>= '0' and <= '9') or '_')
                continue;

            throw new ArgumentException(
                $"Consumer group id '{consumerGroupId}' is invalid: the character '{c}' is not " +
                "allowed. A group id is used verbatim as the consumer's DI key, the settings key, " +
                "the job name and part of the PostgreSQL partition name, so it must contain only " +
                "lowercase ASCII letters, digits and underscores (for example 'es_group')." +
                suppliedBy,
                nameof(consumerGroupId));
        }

        return consumerGroupId;
    }
}
