using Microsoft.Extensions.DependencyInjection;
using Sa.Classes;
using Sa.Outbox.PlugServices;
using Sa.Outbox.Telemetry;
using System.Buffers;

namespace Sa.Outbox.Delivery;

internal sealed class OutboxReader<TMessage>(IServiceProvider services, OutboxGroupKey key) : IOutboxReader<TMessage>
{
    private readonly IOutboxConsumerManager _groups = services.GetRequiredService<IOutboxConsumerManager>();
    private readonly OutboxProviderInitialization _initialization = services.GetRequiredService<OutboxProviderInitialization>();
    private readonly IOutboxDeliveryManager _manager = services.GetRequiredService<IOutboxStorage>().DeliveryManager(key.ProviderKey);
    private readonly FilterFactory _filters = services.GetRequiredService<FilterFactory>();
    private readonly IDeliveryBatcher _batcher = services.GetRequiredService<IDeliveryBatcher>();
    private readonly IOutboxContextFactory _contexts = services.GetRequiredService<IOutboxContextFactory>();
    private readonly TimeProvider _clock = services.GetService<TimeProvider>() ?? TimeProvider.System;
    private readonly OutboxMetrics? _metrics = services.GetService<OutboxMetrics>();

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
        await _initialization.EnsureAsync(key.ProviderKey, cancellationToken).ConfigureAwait(false);
        var filter = _filters.CreateFilter<TMessage>(tenantId, key.GroupId, _clock.GetUtcNow(),
            settings.LookbackInterval, settings.BatchingWindow, key.ProviderKey);
        int size = await _batcher.CalculateBatchSizeAsync(limit, filter, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        if (size <= 0) return EmptyBatch.Instance;

        size = Math.Min(size, limit);
        var buffer = ArrayPool<IOutboxContextOperations<TMessage>>.Shared.Rent(size);
        int count = 0;
        try
        {
            count = await _manager.RentDelivery(buffer.AsMemory(0, size), settings.LockDuration, filter, cancellationToken)
                .ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            if (count == 0) return EmptyBatch.Instance;
            var batch = new Batch(this, settings, filter, buffer, count);
            buffer = null;
            return batch;
        }
        finally
        {
            if (buffer != null) ReturnBuffer(buffer, count, confirmed: false);
        }
    }

    private void ReturnBuffer(IOutboxContextOperations<TMessage>[] buffer, int count, bool confirmed)
    {
        try
        {
            if (!confirmed && count > 0) _manager.DiscardDelivery<TMessage>(buffer.AsMemory(0, count));
            foreach (var context in buffer.AsSpan(0, count)) _contexts.ReturnToPool(context);
        }
        finally
        {
            ArrayPool<IOutboxContextOperations<TMessage>>.Shared.Return(buffer, clearArray: true);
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

    private sealed class Batch : IOutboxBatch<TMessage>
    {
        private readonly OutboxReader<TMessage> _reader;
        private readonly OutboxConsumerSettings _settings;
        private readonly OutboxMessageFilter _filter;
        private readonly CancellationTokenSource _consumer = new();
        private readonly DeliveryLease _lease;
        private readonly LockRenewerHandle _locker;
        private readonly int _count;
        private IOutboxContextOperations<TMessage>[]? _buffer;
        private bool _ending;
        private TaskCompletionSource? _waiter;

        internal Batch(OutboxReader<TMessage> reader, OutboxConsumerSettings settings,
            OutboxMessageFilter filter, IOutboxContextOperations<TMessage>[] buffer, int count)
        {
            _reader = reader;
            _settings = settings;
            _filter = filter;
            _buffer = buffer;
            _count = count;
            _lease = new DeliveryLease(_consumer, reader._clock, reader._metrics);
            _locker = _lease.Start(reader._manager, settings, filter, Messages, CancellationToken.None);
        }

        public CancellationToken LeaseToken => _consumer.Token;

        public ReadOnlyMemory<IOutboxContextOperations<TMessage>> Messages
            => (_buffer ?? throw new ObjectDisposedException(nameof(Batch))).AsMemory(0, _count);

        public ValueTask AckAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return EndAsync(true, cancellationToken);
        }

        public ValueTask DisposeAsync() => EndAsync(false, CancellationToken.None);

        private ValueTask EndAsync(bool acknowledge, CancellationToken cancellationToken)
        {
            lock (_lease)
            {
                if (_ending)
                {
                    if (acknowledge) throw new InvalidOperationException("The batch is already closing or closed.");
                    if (_buffer == null) return default;
                    _waiter ??= new(TaskCreationOptions.RunContinuationsAsynchronously);
                    return new ValueTask(_waiter.Task);
                }
                _ending = true;
            }
            return FinishAsync(acknowledge, cancellationToken);
        }

        private async ValueTask FinishAsync(bool acknowledge, CancellationToken cancellationToken)
        {
            bool confirmed = false;
            try
            {
                try
                {
                    if (acknowledge)
                    {
                        await ConfirmAsync(cancellationToken).ConfigureAwait(false);
                        confirmed = true;
                    }
                }
                finally
                {
                    await _lease.StopAsync(_locker).ConfigureAwait(false);
                }
            }
            catch (Exception ex) when (cancellationToken.IsCancellationRequested)
            {
                throw new OperationCanceledException(ex.Message, ex, cancellationToken);
            }
            catch (LockRenewalException ex)
            {
                throw new InvalidOperationException("The batch lease was lost.", ex);
            }
            finally
            {
                ReleaseBuffer(confirmed);
            }
        }

        private void ReleaseBuffer(bool confirmed)
        {
            try
            {
                _reader.ReturnBuffer(_buffer!, _count, confirmed);
            }
            finally
            {
                lock (_lease)
                {
                    _buffer = null;
                    _waiter?.TrySetResult();
                }
            }
        }

        private async ValueTask ConfirmAsync(CancellationToken cancellationToken)
        {
            await _lease.BeginReleaseAsync(cancellationToken).ConfigureAwait(false);
            var messages = Messages;
            DeliveryOutcomePolicy.PostHandle(messages.Span, _settings.MaxDeliveryAttempts);
            int confirmed = await _reader._manager.ReturnDelivery(messages,
                _filter with { NowDate = _reader._clock.GetUtcNow() }, cancellationToken).ConfigureAwait(false);
            if (confirmed != _count)
            {
                _reader._metrics?.RecordUnconfirmed(_settings.ProviderKey, _settings.ConsumerGroupId, _count - confirmed);
                throw new InvalidOperationException($"Confirmed {confirmed} of {_count} messages.");
            }
            _reader._metrics?.RecordDelivery(_settings.ProviderKey, _settings.ConsumerGroupId, DeliveryOutcomeCounts.For(messages.Span));
            _reader._metrics?.For(_settings.ProviderKey).Confirmed(_filter, messages, _reader._clock.GetUtcNow());
        }
    }
}
