using Microsoft.Extensions.DependencyInjection;
using Sa.Extensions;
using Sa.Outbox.Telemetry;
using System.Collections.Concurrent;

namespace Sa.Outbox.Delivery;

/// <summary>
/// Processes messages using a consumer in scope
/// </summary>
internal sealed class DeliveryLifetimeInvoker(IServiceProvider serviceProvider, OutboxTelemetry? telemetry = null,
    IDeliveryBackoffStrategy? backoffStrategy = null) : IDeliveryLifetimeInvoker
{

    // Keyed by closed consumer contract and group rather than by group alone: a group id is only unique
    // per message type, so keying by group alone would hand a second TMessage the first one's
    // consumer instance and fail the cast below with InvalidCastException inside the delivery path.
    private readonly ConcurrentDictionary<(Type Contract, string ProviderKey, string ConsumerGroupId), IConsumer> _singletonConsumers = new();

    // Method to process messages using a consumer in scope
    public Task ConsumeInScope<TMessage>(
        OutboxConsumerSettings settings,
        OutboxMessageFilter filter,
        ReadOnlyMemory<IOutboxContextOperations<TMessage>> messages,
        CancellationToken cancellationToken)
    {
        if (settings.SingleConsumerKey is { } key)
            return ProcessIndividually(key, settings.AsSingleton, messages, cancellationToken);

        return settings.AsSingleton
            ? ProcessInSingleton(settings, filter, messages, cancellationToken)
            : ProcessInNewScope(settings, filter, messages, cancellationToken);
    }

    private async Task ProcessIndividually<TMessage>(
        object key, bool asSingleton,
        ReadOnlyMemory<IOutboxContextOperations<TMessage>> messages,
        CancellationToken cancellationToken)
    {
        var consumer = asSingleton ? ResolveSingle<TMessage>(key) : null;
        var contextual = consumer as ContextConsumer<TMessage>;
        var singleton = consumer as IConsumer<TMessage>;

        for (int i = 0; i < messages.Length; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var message = messages.Span[i];
            using var activity = telemetry?.Options.AutoStartConsumerSpan == true
                ? telemetry.StartConsume(message)
                : null;
            try
            {
                if (contextual is not null)
                    await contextual.ConsumeAsync(message, cancellationToken).ConfigureAwait(false);
                else if (singleton is not null)
                    await singleton.ConsumeAsync(message.Payload, cancellationToken).ConfigureAwait(false);
                else
                    await ConsumeScoped(key, message.Payload, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (!ex.IsCritical() &&
                !(ex is OperationCanceledException && cancellationToken.IsCancellationRequested))
            {
                if (message.DeliveryResult.Code.IsPending())
                    DeliveryOutcomePolicy.Retry(message, ex, backoffStrategy ?? ExponentialDeliveryBackoffStrategy.Shared);
            }
        }
    }

    private IConsumer ResolveSingle<TMessage>(object key)
    {
        var group = (OutboxGroupKey)key;
        return _singletonConsumers.GetOrAdd((typeof(IConsumer<TMessage>), group.ProviderKey, group.GroupId),
            static (_, state) => (IConsumer?)state.Provider.GetKeyedService<ContextConsumer<TMessage>>(state.Key)
                ?? state.Provider.GetRequiredKeyedService<IConsumer<TMessage>>(state.Key),
            (Provider: serviceProvider, Key: key));
    }

    private async ValueTask ConsumeScoped<TMessage>(object key, TMessage payload, CancellationToken cancellationToken)
    {
        await using var scope = serviceProvider.CreateAsyncScope();
        var consumer = scope.ServiceProvider.GetRequiredKeyedService<IConsumer<TMessage>>(key);
        await consumer.ConsumeAsync(payload, cancellationToken).ConfigureAwait(false);
    }

    private Task ProcessInSingleton<TMessage>(
        OutboxConsumerSettings settings,
        OutboxMessageFilter filter,
        ReadOnlyMemory<IOutboxContextOperations<TMessage>> messages,
        CancellationToken cancellationToken)
    {
        var consumer = GetOrCreateSingletonConsumer<TMessage>(settings);
        return ProcessMessages(consumer, settings, filter, messages, cancellationToken);
    }

    private async Task ProcessInNewScope<TMessage>(
        OutboxConsumerSettings settings,
        OutboxMessageFilter filter,
        ReadOnlyMemory<IOutboxContextOperations<TMessage>> messages,
        CancellationToken cancellationToken)
    {
        await using var scope = serviceProvider.CreateAsyncScope();
        IBatchConsumer<TMessage> consumer = GetConsumer<TMessage>(scope.ServiceProvider, settings);
        await ProcessMessages(consumer, settings, filter, messages, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Resolves the consumer by the provider + group key. Falls back to the plain group id, so a
    /// consumer registered manually under the legacy string key (or before multi-provider existed)
    /// keeps resolving.
    /// </summary>
    private static IBatchConsumer<TMessage> GetConsumer<TMessage>(IServiceProvider sp, OutboxConsumerSettings settings)
    {
        var key = new OutboxGroupKey(settings.ProviderKey, settings.ConsumerGroupId);

        if (settings.ProviderKey != OutboxScope.DefaultKey)
            return sp.GetRequiredKeyedService<IBatchConsumer<TMessage>>(key);

        return sp.GetKeyedService<IBatchConsumer<TMessage>>(key)
            ?? sp.GetRequiredKeyedService<IBatchConsumer<TMessage>>(settings.ConsumerGroupId);
    }

    private async Task ProcessMessages<TMessage>(
        IBatchConsumer<TMessage> consumer,
        OutboxConsumerSettings settings,
        OutboxMessageFilter filter,
        ReadOnlyMemory<IOutboxContextOperations<TMessage>> messages,
        CancellationToken cancellationToken)
    {
        // A short batch is still a batch. Its consumer owns the per-message activity scopes.
        using var activity = settings.MaxBatchSize == 1 && messages.Length == 1
            && telemetry?.Options.AutoStartConsumerSpan == true
            ? telemetry.StartConsume(messages.Span[0])
            : null;
        await consumer.ConsumeAsync(settings, filter, messages, cancellationToken).ConfigureAwait(false);
    }

    private IBatchConsumer<TMessage> GetOrCreateSingletonConsumer<TMessage>(OutboxConsumerSettings settings)
    {
        var key = (typeof(IBatchConsumer<TMessage>), settings.ProviderKey, settings.ConsumerGroupId);

        return (IBatchConsumer<TMessage>)_singletonConsumers.GetOrAdd(
            key,
            static (_, state) => GetConsumer<TMessage>(state.Provider, state.Settings),
            (Provider: serviceProvider, Settings: settings));
    }
}
