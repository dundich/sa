using Microsoft.Extensions.DependencyInjection;
using Sa.Outbox.PlugServices;

namespace Sa.Outbox.Delivery;

internal sealed class OutboxReader<TMessage>(IServiceProvider services, OutboxGroupKey key) : IOutboxReader<TMessage>
{
    private readonly IOutboxConsumerManager _groups = services.GetRequiredService<IOutboxConsumerManager>();
    private readonly OutboxProviderInitialization _initialization = services.GetRequiredService<OutboxProviderInitialization>();
    private readonly IOutboxDeliveryManager _manager = services.GetRequiredService<IOutboxStorage>().DeliveryManager(key.ProviderKey);
    private readonly DeliveryBatchReader _reader = services.GetRequiredService<DeliveryBatchReader>();

    private volatile bool _initialized;

    public ValueTask<IOutboxBatch<TMessage>> ReadAsync(int tenantId, int? batchSize, CancellationToken cancellationToken)
    {
        if (batchSize is <= 0) throw new ArgumentOutOfRangeException(nameof(batchSize));
        cancellationToken.ThrowIfCancellationRequested();
        var settings = _groups.GetSettings(key) ?? throw new InvalidOperationException($"Unknown reader group '{key}'.");
        return settings.Paused
            ? ValueTask.FromResult<IOutboxBatch<TMessage>>(EmptyBatch.Instance)
            : ReadCoreAsync(tenantId, batchSize ?? settings.MaxBatchSize, settings, cancellationToken);
    }

    private async ValueTask<IOutboxBatch<TMessage>> ReadCoreAsync(int tenantId, int limit,
        OutboxConsumerSettings settings, CancellationToken cancellationToken)
    {
        try
        {
            // The reader is bound to one provider. Only cache successful shared warm-up.
            if (!_initialized)
            {
                await _initialization.EnsureAsync(key.ProviderKey, cancellationToken).ConfigureAwait(false);
                _initialized = true;
            }
            var batch = await _reader.ReadAsync<TMessage>(tenantId, settings, limit, _manager, cancellationToken)
                .ConfigureAwait(false);
            return batch is null ? EmptyBatch.Instance : batch;
        }
        catch (OperationCanceledException ex) when (cancellationToken.IsCancellationRequested && ex.CancellationToken != cancellationToken)
        {
            throw new OperationCanceledException(ex.Message, ex, cancellationToken);
        }
    }

    private sealed class EmptyBatch : IOutboxBatch<TMessage>
    {
        internal static readonly EmptyBatch Instance = new();
        public ReadOnlyMemory<IOutboxContextOperations<TMessage>> Messages => default;
        public CancellationToken LeaseToken => default;
        public ValueTask DisposeAsync() => default;
        public ValueTask AckAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return default;
        }
    }
}
