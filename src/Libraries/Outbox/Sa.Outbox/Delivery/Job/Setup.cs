using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Sa.Outbox.PlugServices;
using Sa.Schedule;
using System.Diagnostics.CodeAnalysis;

namespace Sa.Outbox.Delivery.Job;

internal static class Setup
{
    public static IServiceCollection AddDeliveryJob<
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TConsumer, TMessage, TContract>(
            this IServiceCollection services,
            string consumerGroupId,
            bool isSingleton,
            Action<IServiceProvider, OutboxConsumerSettingsBuilder>? configure = null,
            Guid? jobId = null,
            string scopeKey = OutboxScope.DefaultKey,
            string? configurationKey = null)
        where TConsumer : class, TContract
        where TContract : class, IConsumer
    {

        ArgumentNullException.ThrowIfNullOrWhiteSpace(consumerGroupId);

        var groupKey = new OutboxGroupKey(scopeKey, consumerGroupId);

        bool single = typeof(TContract) == typeof(IConsumer<TMessage>);
        RegisterConsumer<TConsumer, TMessage, TContract>(services, isSingleton, groupKey, single);
        return services.ScheduleDelivery<TMessage>(groupKey, single, isSingleton, configure, jobId, configurationKey);
    }

    internal static IServiceCollection ScheduleDelivery<TMessage>(
        this IServiceCollection services,
        OutboxGroupKey groupKey,
        bool single,
        bool isSingleton,
        Action<IServiceProvider, OutboxConsumerSettingsBuilder>? configure,
        Guid? jobId,
        string? configurationKey)
    {
        var scopeKey = groupKey.ProviderKey;
        var consumerGroupId = groupKey.GroupId;

        // A job id we own: the delivery job is registered below with a factory carrying the
        // composite group key, and AddJob's TryAddKeyedScoped must not replace it.
        Guid resolvedJobId = jobId ?? Guid.NewGuid();

        services.AddKeyedScoped<DeliveryJob<TMessage>>(resolvedJobId, (sp, _) => new DeliveryJob<TMessage>(
            sp.GetRequiredService<IDeliveryProcessor>(),
            sp.GetRequiredService<IOutboxConsumerManager>(),
            sp.GetRequiredService<IOutboxIdleStateRegistry>(),
            sp.GetRequiredService<OutboxProviderInitialization>(),
            groupKey));

        services.RegisterGroup<TMessage>(groupKey, single, isSingleton, configure, configurationKey);

        services.AddSaSchedule(scopeKey, builder =>
        {
            builder.UseHostedService();

            builder.AddJob<DeliveryJob<TMessage>>((sp, jobBuilder) =>
            {
                // Second line of defence for the provider installation: the hosted validator
                // normally runs first, but a container whose schedule was registered before the
                // provider must not start delivering against a broken installation. The registry
                // validates registrations without constructing provider services (no connections
                // are opened while job settings are built). Absent a registry this is a no-op.
                _ = OutboxProviderResolution.Optional<IOutboxProviderRegistry>(sp, scopeKey);

                // Read the same snapshot used by manual delivery, without re-running configure.
                var manager = sp.GetRequiredService<IOutboxConsumerManager>();
                // The first schedule resolution can follow a runtime unregister.
                if (manager.GetSettings(groupKey) is not { } settings)
                {
                    jobBuilder.Disable();
                    return;
                }

                // Timing is adaptive: the job reports each run's outcome into this state and the
                // timing reads it back here. Fixed-interval behavior is preserved when
                // IdleMaxInterval is zero.
                var idleStates = sp.GetRequiredService<IOutboxIdleStateRegistry>();
                OutboxIdleState idleState = idleStates.GetOrAdd(
                    groupKey,
                    settings.Interval,
                    settings.IdleMaxInterval);

                jobBuilder
                    .WithTiming(new AdaptiveIdleTiming(idleState))
                    .WithInitialDelay(settings.InitialDelay)
                    .WithConcurrencyLimit(settings.ConcurrencyLimit)
                    .WithMaxConcurrency(settings.MaxConcurrency)
                    .WithName(consumerGroupId)
                    .ConfigureErrorHandling(c => c.ThenCloseApplication());

            }, resolvedJobId);

            builder.AddInterceptor<DeliveryJobInterceptor>();
        });

        return services;
    }

    internal static void RegisterGroup<TMessage>(
        this IServiceCollection services,
        OutboxGroupKey groupKey,
        bool single,
        bool isSingleton,
        Action<IServiceProvider, OutboxConsumerSettingsBuilder>? configure,
        string? configurationKey,
        bool manual = false)
    {
        var scopeKey = groupKey.ProviderKey;
        var consumerGroupId = groupKey.GroupId;
        foreach (var descriptor in services)
        {
            if (descriptor.ImplementationInstance is DeliveryGroupSettingsRegistration existing
                && existing.ProviderKey == scopeKey && existing.ConsumerGroupId == consumerGroupId
                && (manual || existing.Manual))
            {
                throw new InvalidOperationException($"Manual reader group '{groupKey}' must have a unique registration.");
            }
        }

        services.AddSingleton(new DeliveryGroupSettingsRegistration(
            consumerGroupId,
            scopeKey,
            isSingleton,
            BuildSettings,
            single,
            typeof(TMessage),
            manual));

        OutboxConsumerSettings BuildSettings(IServiceProvider sp)
        {
            var builder = new OutboxConsumerSettingsBuilder()
                .WithConsumerGroupId(consumerGroupId)
                .WithProviderKey(scopeKey)
                .AsSingleton(isSingleton);

            if (manual || single) builder.WithNoBatchingWindow();

            var provider = ResolveOptions(sp, scopeKey);
            builder.WithMaxBatchSize(single ? 1 : provider.DefaultMaxBatchSize);
            string? sectionKey = configurationKey
                ?? sp.GetService<OutboxDeliveryConfiguration>()?.ResolveSection(consumerGroupId);

            provider.TryApply(consumerGroupId, sectionKey, builder);
            configure?.Invoke(sp, builder);

            // The keyed registration owns identity and scope, even when a shared
            // configuration delegate or section sets conflicting values.
            return builder
                .WithConsumerGroupId(consumerGroupId)
                .WithProviderKey(scopeKey)
                .AsSingleton(isSingleton)
                .BuildWithDefaults(provider);
        }
    }

    private static readonly NoopDeliveryGroupOptionsProvider CoreDefaults = new();

    private static IDeliveryGroupOptionsProvider ResolveOptions(IServiceProvider sp, string scopeKey)
    {
        if (sp.GetKeyedService<IDeliveryGroupOptionsProvider>(scopeKey) is { } provider)
            return provider;

        // An application-wide options provider is a valid fallback. The compatibility alias of
        // the default storage provider belongs only to that provider.
        var fallback = sp.GetRequiredService<IDeliveryGroupOptionsProvider>();
        if (scopeKey != OutboxScope.DefaultKey && fallback is not NoopDeliveryGroupOptionsProvider
            && ReferenceEquals(fallback, sp.GetKeyedService<IDeliveryGroupOptionsProvider>(OutboxScope.DefaultKey)))
        {
            return CoreDefaults;
        }

        return fallback;
    }

    // Only the composite registration owns disposal. DI tracks a disposable returned
    // by a factory again, even when another service already owns that same instance.
    private sealed class ConsumerAlias<TMessage>(IBatchConsumer<TMessage> consumer) : IBatchConsumer<TMessage>
    {
        public ValueTask ConsumeAsync(
            OutboxConsumerSettings settings,
            OutboxMessageFilter filter,
            ReadOnlyMemory<IOutboxContextOperations<TMessage>> messages,
            CancellationToken cancellationToken)
            => consumer.ConsumeAsync(settings, filter, messages, cancellationToken);
    }

    private static void RegisterConsumer<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TConsumer, TMessage, TContract>(
        IServiceCollection services,
        bool isSingleton,
        OutboxGroupKey key,
        bool single)
        where TConsumer : class, TContract
        where TContract : class, IConsumer
    {
        if (isSingleton)
        {
            services.AddKeyedSingleton<TContract, TConsumer>(key);
        }
        else
        {
            services.AddKeyedScoped<TContract, TConsumer>(key);
        }

        // Backward compatibility: the default provider's consumer is also reachable by the plain
        // group id, which is what code (and tests) registered before multi-provider used.
        if (single || !string.Equals(key.ProviderKey, OutboxScope.DefaultKey, StringComparison.Ordinal))
            return;

        if (isSingleton)
        {
            services.TryAddKeyedSingleton<IBatchConsumer<TMessage>>(
                key.GroupId, ResolveAlias);
        }
        else
        {
            services.TryAddKeyedScoped<IBatchConsumer<TMessage>>(
                key.GroupId, ResolveAlias);
        }

        IBatchConsumer<TMessage> ResolveAlias(IServiceProvider sp, object? _)
        {
            var consumer = sp.GetRequiredKeyedService<IBatchConsumer<TMessage>>(key);
            return consumer is IDisposable or IAsyncDisposable ? new ConsumerAlias<TMessage>(consumer) : consumer;
        }
    }
}
