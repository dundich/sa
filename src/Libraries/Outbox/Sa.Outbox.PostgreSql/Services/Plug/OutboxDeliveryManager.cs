using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Sa.Classes;
using Sa.Extensions;
using Sa.Outbox.Delivery;
using Sa.Outbox.PlugServices;
using Sa.Outbox.PostgreSql.Commands;
using Sa.Outbox.PostgreSql.Poison;
using Sa.Outbox.Telemetry;
using System.Collections.ObjectModel;
using System.Runtime.CompilerServices;

namespace Sa.Outbox.PostgreSql.Services.Plug;


internal sealed partial class OutboxDeliveryManager(
    IStartDeliveryCommand startCmd
    , IErrorDeliveryCommand errorCmd
    , IFinishDeliveryCommand finishCmd
    , IExtendDeliveryCommand extendCmd
    , IOutboxPartRepository partRepository
    , IOutboxTaskLoader loader
    , OutboxDeliveryEnvironment environment
) : IOutboxDeliveryManager, IBatchLeaseRenewer
{
    private readonly TimeProvider _clock = environment.Clock;
    private readonly PgOutboxRoutes _routes = environment.Routes;
    private readonly PgOutboxSchema _schema = environment.Schema;
    // Weak keys cover failed rents. Recycled contexts stay rooted by the pool, so both
    // successful returns and abandoned reader batches must explicitly drop their originals.
    private readonly ConditionalWeakTable<IOutboxContext, byte[]>? _originals =
        environment.PoisonHandler is NoOpPgOutboxPoisonHandler ? null : new();
    private readonly IPgOutboxPoisonHandler _poisonHandler = environment.PoisonHandler;
    private readonly IFailRentedCommand _failRentedCmd = environment.FailRentedCommand;
    private readonly OutboxProviderMetrics _metrics = environment.Metrics;
    private readonly ILogger _logger = environment.Logger ?? NullLogger<OutboxDeliveryManager>.Instance;
    public async Task<int> RentDelivery<TMessage>(
        Memory<IOutboxContextOperations<TMessage>> writeBuffer,
        TimeSpan lockDuration,
        OutboxMessageFilter filter,
        CancellationToken cancellationToken)
    {
        using var poll = _metrics.Database("poll");
        var batchSize = writeBuffer.Length;

        cancellationToken.ThrowIfCancellationRequested();
        if (batchSize == 0) return 0;

        _routes.ValidateDelivery<TMessage>(filter);
        await _schema.EnsureAsync(cancellationToken).ConfigureAwait(false);
        filter = filter with { NowDate = _clock.GetUtcNow() };
        await EnsurePartsAsync(filter, cancellationToken);

        LoadGroupResult load;
        using (_metrics.Database("load"))
            load = await loader.LoadNewTasksAsync(filter, batchSize, cancellationToken);

        if (load.KnownEmpty)
        {
            cancellationToken.ThrowIfCancellationRequested();
            _metrics.Empty();
            return 0;
        }

        // A load alone cannot tell whether old work is due.
        var state = new RentState(_clock, _originals) { Cursor = load.Cursor };
        var started = _clock.GetUtcNow();
        int rented;
        using (_metrics.Database("rent"))
            rented = await startCmd.ExecuteFill(writeBuffer, lockDuration, filter, state, cancellationToken);
        load.Entry?.ReportRent(rented == 0 && state.Failures is null);
        if (rented == 0) _metrics.Empty();
        var interval = TimeSpan.FromMilliseconds(Math.Clamp(lockDuration.TotalMilliseconds / 3, 1, int.MaxValue));

        if (state.Failures is { } failures)
        {
            // The core renewer only starts after RentDelivery returns.
            await using var renewer = LockRenewer.KeepLocked(interval,
                token => ExtendDeliveryAsync(lockDuration, filter with { NowDate = _clock.GetUtcNow() }, token),
                cancellationToken: cancellationToken);
            await HandleRentFailuresAsync(failures, filter, cancellationToken).ConfigureAwait(false);
        }

        cancellationToken.ThrowIfCancellationRequested();
        if (rented > 0 && (_clock.GetUtcNow() - started >= interval || state.Failures is not null))
        {
            // Slow reads or a blocked handler can outlive a lease. Only count healthy rows,
            // since failed poison handlers can also leave rows Processing under this transaction.
            long[] ids = new long[rented];
            for (int i = 0; i < rented; i++) ids[i] = writeBuffer.Span[i].DeliveryInfo.TaskId;
            int owned = await extendCmd.ExecuteAsync(lockDuration, filter with { NowDate = _clock.GetUtcNow() },
                ids, cancellationToken).ConfigureAwait(false);
            if (owned != rented) return 0;
        }

        return rented;
    }

    private async Task HandleRentFailuresAsync(
        List<RentFailure> failures,
        OutboxMessageFilter filter,
        CancellationToken cancellationToken)
    {
        foreach (RentFailure failure in failures)
        {
            // A handler or command can cancel its own operation (e.g. HttpClient timeout).
            // Only cancellation of the rent itself should abandon the healthy rows.
            cancellationToken.ThrowIfCancellationRequested();
            if (failure.Expired)
            {
                await _failRentedCmd.ExecuteAsync(failure, false, filter, cancellationToken).ConfigureAwait(false);
                continue;
            }
            var message = new PgOutboxPoisonMessage
            {
                MsgSeq = PgMessageIdentity.Sequence(failure.OutboxId),
                TaskId = failure.TaskId,
                PayloadId = failure.PayloadId,
                TraceId = failure.TraceId,
                PayloadType = failure.PayloadType,
                ConsumerGroup = failure.ConsumerGroup,
                TenantId = failure.TenantId,
                Part = failure.Part,
                Attempt = failure.Attempt + 1,
                StatusCode = DeliveryStatusCode.MaximumAttemptsError,
                StatusMessage = failure.Exception.Message,
                Exception = failure.Exception,
                Payload = failure.Payload,
            };

            PgOutboxPoisonAction action;
            try
            {
                action = await _poisonHandler.HandleAsync(message, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                cancellationToken.ThrowIfCancellationRequested();
                LogPoisonHandlerFailed(_logger, message.PayloadType, message.PayloadId, ex);
                // Leave the task Processing with its current lease: after expiry it is re-rented
                // and the deserialization failure reaches the handler again.
                continue;
            }

            bool persistError = action switch
            {
                PgOutboxPoisonAction.Default => true,
                PgOutboxPoisonAction.Handled => false,
                _ => throw new InvalidOperationException(
                    $"Unknown PostgreSQL Outbox poison action: {action}."),
            };

            try
            {
                int confirmed = await _failRentedCmd
                    .ExecuteAsync(failure, persistError, filter, cancellationToken)
                    .ConfigureAwait(false);

                // Malformed rows never reach DeliveryTenant. A lost lease updates zero rows.
                if (confirmed > 0)
                    _metrics.RecordDead(filter.ConsumerGroupId, confirmed);
            }
            catch (Exception ex)
            {
                cancellationToken.ThrowIfCancellationRequested();
                // Одно неудачное завершение яда не должно ломать аренду всей партии: здоровые
                // сообщения уже сданы вызывающему, остальные ядовитые задачи завершатся в следующем
                // проходе после истечения аренды.
                LogRentFailureFinalizationFailed(_logger, failure.PayloadType, failure.PayloadId, ex);
            }
        }
    }

    public async Task<int> ReturnDelivery<TMessage>(
        ReadOnlyMemory<IOutboxContextOperations<TMessage>> messages,
        OutboxMessageFilter filter,
        CancellationToken cancellationToken)
    {
        using var confirm = _metrics.Database("confirm");
        // One pass over the batch (M7): error contexts and delivery-part keys are derived here,
        // each deduplicated as it goes. Delivery parts are keyed by day (M6): the partition is
        // daily, so the exact timestamp is noise that used to fan one batch into several EnsureParts
        // round trips.
        //
        // The parts are kept in a dictionary keyed by the same (day, tenant, part) tuple the
        // repository dedupes by, so the record is copied once per *distinct* part instead of once
        // per message. The old HashSet.Add(partInfo with {...}) allocated a new OutboxPartInfo for
        // every delivered message, which is the common case: one part repeated across the batch.
        List<IOutboxContextOperations<TMessage>>? errs = null;
        Dictionary<(DateTimeOffset Day, int TenantId, string Part), OutboxPartInfo> deliveryParts = new();

        foreach (IOutboxContextOperations<TMessage> context in messages.Span)
        {
            var day = context.DeliveryResult.CreatedAt.StartOfDay();
            OutboxPartInfo part = context.DeliveryInfo.PartInfo;
            var partKey = (day, part.TenantId, part.Part);

            if (!deliveryParts.ContainsKey(partKey))
            {
                deliveryParts[partKey] = part with { CreatedAt = day };
            }

            if (context.Exception is not null && context.DeliveryResult.Code.IsError())
            {
                (errs ??= []).Add(context);
            }
        }

        // The interceptor runs before any database write and picks the strategy per message:
        //   Default  -> keep the built-in __error$ insert;
        //   Handled  -> the handler owns the error record, skip __error$;
        //   throwing -> leave the task Processing so it is re-rented and the handler runs again.
        List<IOutboxContextOperations<TMessage>>? errorLogs = errs is null
            ? null
            : await InterceptPoisonHandlersAsync(errs, cancellationToken).ConfigureAwait(false);

        // Delivery-log and error-log partitions are independent DDL on different tables — run the
        // ensures concurrently instead of awaiting them in sequence (M6).
        Task<int> ensureDelivery = partRepository.EnsureDeliveryPartsAsync(deliveryParts.Values, cancellationToken);
        if (errorLogs is { Count: > 0 })
        {
            var days = errorLogs.Select(context => context.DeliveryResult.CreatedAt.StartOfDay()).Distinct();
            await Task.WhenAll(ensureDelivery, partRepository.EnsureErrorPartsAsync(days, cancellationToken)).ConfigureAwait(false);
        }
        else
        {
            await ensureDelivery.ConfigureAwait(false);
        }

        IReadOnlyDictionary<long, ErrorInfo> errors = errorLogs is not { Count: > 0 }
            ? ReadOnlyDictionary<long, ErrorInfo>.Empty
            : await errorCmd.ExecuteAsync(errorLogs.ToArray(), cancellationToken).ConfigureAwait(false);

        int finished = await finishCmd.ExecuteAsync(messages, errors, filter, cancellationToken).ConfigureAwait(false);
        DiscardDelivery(messages);
        return finished;
    }

    public void DiscardDelivery<TMessage>(ReadOnlyMemory<IOutboxContextOperations<TMessage>> messages)
    {
        if (_originals is null) return;
        foreach (var context in messages.Span) _originals.Remove(context);
    }

    /// <summary>
    /// Hands every permanent failure to <see cref="IPgOutboxPoisonHandler"/> before the batch is
    /// finalized and returns only the contexts whose handler chose
    /// <see cref="PgOutboxPoisonAction.Default"/> — those still need the <c>__error$</c> row.
    /// </summary>
    private async Task<List<IOutboxContextOperations<TMessage>>?> InterceptPoisonHandlersAsync<TMessage>(
        List<IOutboxContextOperations<TMessage>> errs,
        CancellationToken cancellationToken)
    {
        if (_originals is null) return errs;

        List<IOutboxContextOperations<TMessage>>? persist = null;

        foreach (IOutboxContextOperations<TMessage> context in errs)
        {
            if (!_originals.TryGetValue(context, out byte[]? payload))
                throw new InvalidOperationException("The original rented payload is unavailable.");

            var message = new PgOutboxPoisonMessage
            {
                MsgSeq = PgMessageIdentity.Sequence(context.OutboxId),
                TaskId = context.DeliveryInfo.TaskId,
                PayloadId = context.PayloadId,
                TraceId = context.TraceId,
                PayloadType = typeof(TMessage).FullName ?? typeof(TMessage).Name,
                ConsumerGroup = context.DeliveryInfo.PartInfo.Part,
                TenantId = context.PartInfo.TenantId,
                Part = context.PartInfo.Part,
                Attempt = context.DeliveryInfo.Attempt + 1,
                StatusCode = context.DeliveryResult.Code,
                StatusMessage = context.DeliveryResult.Message,
                Exception = context.Exception ?? throw new InvalidOperationException("Missing delivery exception."),
                Payload = payload
            };

            PgOutboxPoisonAction action;

            try
            {
                action = await _poisonHandler.HandleAsync(message, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                LogPoisonHandlerFailed(_logger, message.PayloadType, message.PayloadId, ex);

                // Do not finalize the task: it must remain claimable so the handler is retried.
                throw;
            }

            switch (action)
            {
                case PgOutboxPoisonAction.Default:
                    (persist ??= []).Add(context);
                    break;

                case PgOutboxPoisonAction.Handled:
                    break;

                default:
                    throw new InvalidOperationException(
                        $"Unknown PostgreSQL Outbox poison action: {action}.");
            }
        }

        return persist;
    }

    public Task<int> RenewBatchAsync<TMessage>(
        ReadOnlyMemory<IOutboxContextOperations<TMessage>> messages,
        TimeSpan duration,
        OutboxMessageFilter filter,
        CancellationToken cancellationToken)
    {
        var ids = new long[messages.Length];
        for (int i = 0; i < ids.Length; i++) ids[i] = messages.Span[i].DeliveryInfo.TaskId;
        return extendCmd.ExecuteAsync(duration, filter, ids, cancellationToken);
    }

    public Task<int> ExtendDeliveryAsync(
        TimeSpan lockExpiration,
        OutboxMessageFilter filter,
        CancellationToken cancellationToken)
            => extendCmd.ExecuteAsync(lockExpiration, filter, null, cancellationToken);

    private async Task EnsurePartsAsync(OutboxMessageFilter filter, CancellationToken cancellationToken)
    {
        // Message and task table partitions are independent DDL on different tables — run the two
        // ensures concurrently instead of awaiting them in sequence (M6).
        Task<int> msgParts = partRepository.EnsureMsgPartsAsync(
            [new OutboxPartInfo(filter.TenantId, filter.Part, filter.NowDate)],
            cancellationToken);
        Task<int> taskParts = partRepository.EnsureTaskPartsAsync(
            [new OutboxPartInfo(filter.TenantId, filter.ConsumerGroupId, filter.NowDate)],
            cancellationToken);

        await Task.WhenAll(msgParts, taskParts).ConfigureAwait(false);
    }

    [LoggerMessage(
        EventId = 5201,
        Level = LogLevel.Error,
        Message = "PostgreSQL Outbox poison handler failed for {PayloadType}/{PayloadId}; the task is left Processing and will be re-rented.")]
    static partial void LogPoisonHandlerFailed(ILogger logger, string payloadType, string payloadId, Exception exception);

    [LoggerMessage(
        EventId = 5202,
        Level = LogLevel.Error,
        Message = "PostgreSQL Outbox rent failure finalization failed for {PayloadType}/{PayloadId}; the task stays Processing and will be retried.")]
    static partial void LogRentFailureFinalizationFailed(ILogger logger, string payloadType, string payloadId, Exception exception);
}

/// <summary>
/// The provider collaborators of one delivery manager: the clock, the permanent-failure
/// sink, and the optional logger. Bundled so the manager constructor stays inside the analyser's
/// parameter budget; the logger is the only optional member.
/// </summary>
/// <param name="Clock">Clock used for lease deadlines.</param>
/// <param name="PoisonHandler">Sink consulted before a permanent failure is finalized.</param>
/// <param name="FailRentedCommand">Command that finalizes a task whose payload could not be materialized.</param>
/// <param name="Schema">Provider readiness shared with the publisher.</param>
/// <param name="Routes">Registered routes for this provider.</param>
/// <param name="Metrics">The shared delivery counters.</param>
/// <param name="Logger">Logger of the manager; <see langword="null"/> keeps logging off for this instance.</param>
internal sealed record OutboxDeliveryEnvironment(
    TimeProvider Clock,
    IPgOutboxPoisonHandler PoisonHandler,
    IFailRentedCommand FailRentedCommand,
    PgOutboxSchema Schema,
    PgOutboxRoutes Routes,
    OutboxProviderMetrics Metrics,
    ILogger<OutboxDeliveryManager>? Logger = null);
