using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Sa.Outbox.PlugServices;
using Sa.Schedule;
using System.Diagnostics.CodeAnalysis;

namespace Sa.Outbox.Delivery.Job;

internal static class Setup
{
    public static IServiceCollection AddDeliveryJob<
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TConsumer, TMessage>(
            this IServiceCollection services,
            string consumerGroupId,
            bool isSingleton,
            Action<IServiceProvider, OutboxConsumerSettingsBuilder>? configure = null,
            Guid? jobId = null,
            string scopeKey = OutboxScope.DefaultKey,
            string? configurationKey = null)
                where TConsumer : class, IConsumer<TMessage>
    {

        ArgumentNullException.ThrowIfNullOrWhiteSpace(consumerGroupId);

        var groupKey = new OutboxGroupKey(scopeKey, consumerGroupId);

        // A job id we own: the delivery job is registered below with a factory carrying the
        // composite group key, and AddJob's TryAddKeyedScoped must not replace it.
        Guid resolvedJobId = jobId ?? Guid.NewGuid();

        services.AddKeyedScoped<DeliveryJob<TMessage>>(resolvedJobId, (sp, _) => new DeliveryJob<TMessage>(
            sp.GetRequiredService<IDeliveryProcessor>(),
            sp.GetRequiredService<IOutboxConsumerManager>(),
            sp.GetRequiredService<IOutboxIdleStateRegistry>(),
            sp.GetRequiredService<OutboxProviderInitialization>(),
            groupKey));

        // The consumer's DI lifetime is the registration identity and cannot be shaped by
        // configuration: AddDelivery = keyed singleton, AddDeliveryScoped = keyed scoped.
        // (The settings' AsSingleton flag mirrors this and is deliberately not a tunable.)
        Registered<TConsumer, TMessage>(services, isSingleton, scopeKey, consumerGroupId);

        services.AddSingleton(new DeliveryGroupSettingsRegistration(
            consumerGroupId,
            scopeKey,
            isSingleton,
            BuildSettings));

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
                OutboxConsumerSettings settings = manager.GetSettings(groupKey)
                    ?? throw new InvalidOperationException(
                        $"No OutboxConsumerSettings for consumer group '{groupKey}'.");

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

        OutboxConsumerSettings BuildSettings(IServiceProvider sp)
        {
            var builder = new OutboxConsumerSettingsBuilder()
                .WithConsumerGroupId(consumerGroupId)
                .WithProviderKey(scopeKey)
                .AsSingleton(isSingleton);

            IDeliveryGroupOptionsProvider provider =
                sp.GetKeyedService<IDeliveryGroupOptionsProvider>(scopeKey)
                ?? sp.GetRequiredService<IDeliveryGroupOptionsProvider>();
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
                .Build();
        }
    }

    // Only the composite registration owns disposal. DI tracks a disposable returned
    // by a factory again, even when another service already owns that same instance.
    private sealed class ConsumerAlias<TMessage>(IConsumer<TMessage> consumer) : IConsumer<TMessage>
    {
        public ValueTask ConsumeAsync(
            OutboxConsumerSettings settings,
            OutboxMessageFilter filter,
            ReadOnlyMemory<IOutboxContextOperations<TMessage>> messages,
            CancellationToken cancellationToken)
            => consumer.ConsumeAsync(settings, filter, messages, cancellationToken);
    }

    private static void Registered<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TConsumer, TMessage>(
        IServiceCollection services,
        bool isSingleton,
        string providerKey,
        string consumerGroupId) where TConsumer : class, IConsumer<TMessage>
    {
        var key = new OutboxGroupKey(providerKey, consumerGroupId);

        if (isSingleton)
        {
            services.AddKeyedSingleton<IConsumer<TMessage>, TConsumer>(key);
        }
        else
        {
            services.AddKeyedScoped<IConsumer<TMessage>, TConsumer>(key);
        }

        // Backward compatibility: the default provider's consumer is also reachable by the plain
        // group id, which is what code (and tests) registered before multi-provider used.
        if (!string.Equals(providerKey, OutboxScope.DefaultKey, StringComparison.Ordinal))
            return;

        if (isSingleton)
        {
            services.TryAddKeyedSingleton<IConsumer<TMessage>>(
                consumerGroupId, ResolveAlias);
        }
        else
        {
            services.TryAddKeyedScoped<IConsumer<TMessage>>(
                consumerGroupId, ResolveAlias);
        }

        IConsumer<TMessage> ResolveAlias(IServiceProvider sp, object? _)
        {
            var consumer = sp.GetRequiredKeyedService<IConsumer<TMessage>>(key);
            return consumer is IDisposable or IAsyncDisposable ? new ConsumerAlias<TMessage>(consumer) : consumer;
        }
    }
}
