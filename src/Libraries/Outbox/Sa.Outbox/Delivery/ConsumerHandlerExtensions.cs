using Microsoft.Extensions.DependencyInjection;

namespace Sa.Outbox.Delivery;

/// <summary>Registers typed delegate handlers without runtime signature discovery.</summary>
public static class ConsumerHandlerExtensions
{
    /// <summary>Register a pull reader keyed by provider and group, without starting a delivery job.</summary>
    public static IDeliveryBuilder AddReader<TMessage>(
        this IDeliveryBuilder builder, string consumerGroupId,
        Action<IServiceProvider, OutboxConsumerSettingsBuilder>? configure = null, string? configurationKey = null)
        => GetBuilder(builder).AddReader<TMessage>(consumerGroupId, configure, configurationKey);

    /// <summary>Handle one payload per call. Complete the registration with Run or RunWithContext inside WithDeliveries.</summary>
    public static ConsumerHandlerBuilder<TMessage> AddConsumer<TMessage>(
        this IDeliveryBuilder builder, string consumerGroupId, Guid? jobId = null, string? configurationKey = null)
        => GetBuilder(builder).BeginHandler<TMessage, TMessage>(consumerGroupId, true, jobId, configurationKey,
            static (services, key, handler) => services.AddKeyedSingleton<IConsumer<TMessage>>(key,
                (sp, _) => new Single<TMessage>(sp, handler)));

    /// <summary>Handle rented contexts as a batch. Do not retain them after the handler returns.</summary>
    public static ConsumerHandlerBuilder<ReadOnlyMemory<IOutboxContextOperations<TMessage>>> AddBatchConsumer<TMessage>(
        this IDeliveryBuilder builder, string consumerGroupId, Guid? jobId = null, string? configurationKey = null)
        => GetBuilder(builder).BeginHandler<TMessage, ReadOnlyMemory<IOutboxContextOperations<TMessage>>>(
            consumerGroupId, false, jobId, configurationKey,
            static (services, key, handler) => services.AddKeyedSingleton<IBatchConsumer<TMessage>>(key,
                (sp, _) => new Batch<TMessage>(sp, handler)));

    private static DeliveryBuilder GetBuilder(IDeliveryBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        return builder as DeliveryBuilder
            ?? throw new NotSupportedException("Delegate handlers require the builder supplied by WithDeliveries.");
    }

    private sealed class Single<T>(IServiceProvider provider, ConsumerHandler<T> handler) : IConsumer<T>
    {
        public ValueTask ConsumeAsync(T message, CancellationToken cancellationToken)
            => handler.Invoke(provider, message, null, cancellationToken);
    }

    private sealed class Batch<T>(IServiceProvider provider,
        ConsumerHandler<ReadOnlyMemory<IOutboxContextOperations<T>>> handler) : IBatchConsumer<T>
    {
        public ValueTask ConsumeAsync(OutboxConsumerSettings settings, OutboxMessageFilter filter,
            ReadOnlyMemory<IOutboxContextOperations<T>> messages, CancellationToken cancellationToken)
            => handler.Invoke(provider, messages, null, cancellationToken);
    }
}
