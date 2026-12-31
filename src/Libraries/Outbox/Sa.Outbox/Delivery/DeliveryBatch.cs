using Sa.Classes;
using Sa.Outbox.PlugServices;
using Sa.Outbox.Telemetry;
using System.Diagnostics;

namespace Sa.Outbox.Delivery;

/// <summary>Owns one nonempty rental until renewal stops and all provider work has finished.</summary>
internal sealed partial class DeliveryBatch<TMessage> : IOutboxBatch<TMessage>
{
    private readonly DeliveryBatchReader _reader;
    private readonly IOutboxDeliveryManager _manager;
    private readonly OutboxConsumerSettings _settings;
    private readonly CancellationTokenSource _consumer = new();
    private readonly CancellationTokenRegistration _callerRegistration;
    private readonly LockRenewerHandle _locker;
    private readonly int _count;
    private IOutboxContextOperations<TMessage>[]? _buffer;
    private bool _ending;
    private TaskCompletionSource? _waiter;

    internal DeliveryBatch(DeliveryBatchReader reader, IOutboxDeliveryManager manager,
        OutboxConsumerSettings settings, OutboxMessageFilter filter,
        IOutboxContextOperations<TMessage>[] buffer, int count, CancellationToken cancellationToken)
    {
        _reader = reader;
        _manager = manager;
        _settings = settings;
        Filter = filter;
        _buffer = buffer;
        _count = count;
        // Detach from the host at the end of the batch without disposing a token held by a handler.
        _callerRegistration = cancellationToken.UnsafeRegister(static state => ((CancellationTokenSource)state!).Cancel(), _consumer);
        try
        {
            _locker = LockRenewer.KeepLocked(settings.LockRenewal, RenewAsync, cancellationToken: cancellationToken);
        }
        catch
        {
            _callerRegistration.Unregister();
            throw;
        }
    }

    internal OutboxMessageFilter Filter { get; }
    internal long StartedAt { get; init; }
    public CancellationToken LeaseToken => _consumer.Token;

    public ReadOnlyMemory<IOutboxContextOperations<TMessage>> Messages
        => (_buffer ?? throw new ObjectDisposedException(nameof(DeliveryBatch<TMessage>))).AsMemory(0, _count);

    public ValueTask AckAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return EndAsync(true, cancellationToken);
    }

    public ValueTask DisposeAsync() => EndAsync(false, CancellationToken.None);

    // The scheduler is the sole owner. Only public ACK and disposal can race.
    internal ValueTask FinishScheduledAsync(bool handled, CancellationToken cancellationToken)
        => FinishAsync(handled, manual: false, cancellationToken);

    private ValueTask EndAsync(bool acknowledge, CancellationToken cancellationToken)
    {
        lock (_locker)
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
        return FinishAsync(acknowledge, manual: true, cancellationToken);
    }

    private async ValueTask FinishAsync(bool acknowledge, bool manual, CancellationToken cancellationToken)
    {
        int confirmed = 0;
        try
        {
            try
            {
                if (!acknowledge) return;
                await BeginReleaseAsync(cancellationToken).ConfigureAwait(false);
                // Scheduled handlers already finalised their outcomes in DeliveryCourier.
                if (manual) DeliveryOutcomePolicy.PostHandle(Messages.Span, _settings.MaxDeliveryAttempts);
                confirmed = await _manager.ReturnDelivery(Messages,
                    Filter with { NowDate = _reader.Clock.GetUtcNow() }, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                try
                {
                    await _locker.DisposeAsync().ConfigureAwait(false);
                }
                catch (LockRenewalException ex) when (_releasing)
                {
                    // ReturnDelivery is authoritative for both confirmed counts and write failures.
                    Activity.Current?.AddException(ex);
                }
            }
            RecordConfirmation(confirmed, manual);
        }
        catch (Exception ex) when (manual && cancellationToken.IsCancellationRequested)
        {
            throw new OperationCanceledException(ex.Message, ex, cancellationToken);
        }
        catch (LockRenewalException ex) when (manual)
        {
            throw new InvalidOperationException("The batch lease was lost.", ex);
        }
        finally
        {
            if (!manual)
            {
                _callerRegistration.Unregister();
                try { await _consumer.CancelAsync().ConfigureAwait(false); }
                catch (AggregateException) { /* A handler callback cannot undo a confirmed delivery. */ }
            }
            ReleaseBuffer(confirmed == _count, manual);
        }
    }

    private void RecordConfirmation(int confirmed, bool manual)
    {
        var metrics = _reader.Metrics;
        if (confirmed == _count)
        {
            metrics?.RecordDelivery(_settings.ProviderKey, _settings.ConsumerGroupId, DeliveryOutcomeCounts.For(Messages.Span));
            metrics?.For(_settings.ProviderKey).Confirmed(Filter, Messages, _reader.Clock.GetUtcNow());
        }
        else
        {
            metrics?.RecordUnconfirmed(_settings.ProviderKey, _settings.ConsumerGroupId, _count - confirmed);
            if (manual) throw new InvalidOperationException($"Confirmed {confirmed} of {_count} messages.");
        }
        if (!manual)
            metrics?.RecordDeliveryDuration(_settings.ProviderKey, _settings.ConsumerGroupId, Stopwatch.GetElapsedTime(StartedAt));
    }

    private void ReleaseBuffer(bool confirmed, bool manual)
    {
        try
        {
            _reader.Release(_manager, _buffer!, _count, confirmed);
        }
        finally
        {
            if (manual)
            {
                lock (_locker)
                {
                    _buffer = null;
                    _waiter?.TrySetResult();
                }
            }
            else
            {
                _buffer = null;
            }
        }
    }
}
