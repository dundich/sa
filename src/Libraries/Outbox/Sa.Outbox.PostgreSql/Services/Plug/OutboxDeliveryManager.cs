using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Sa.Extensions;
using Sa.Outbox.Delivery;
using Sa.Outbox.PlugServices;
using Sa.Outbox.PostgreSql.Commands;
using Sa.Outbox.PostgreSql.Poison;
using Sa.Outbox.Serialization;
using System.Collections.ObjectModel;

namespace Sa.Outbox.PostgreSql.Services.Plug;


internal sealed partial class OutboxDeliveryManager(
    IStartDeliveryCommand startCmd
    , IErrorDeliveryCommand errorCmd
    , IFinishDeliveryCommand finishCmd
    , IExtendDeliveryCommand extendCmd
    , IOutboxPartRepository partRepository
    , IOutboxTaskLoader loader
    , OutboxDeliveryEnvironment environment
) : IOutboxDeliveryManager
{
    private readonly IOutboxMessageSerializer _serializer = environment.Serializer;
    private readonly IPgOutboxPoisonHandler _poisonHandler = environment.PoisonHandler;
    private readonly IFailRentedCommand _failRentedCmd = environment.FailRentedCommand;
    private readonly ILogger _logger = environment.Logger ?? NullLogger<OutboxDeliveryManager>.Instance;
    public async Task<int> RentDelivery<TMessage>(
        Memory<IOutboxContextOperations<TMessage>> writeBuffer,
        TimeSpan lockDuration,
        OutboxMessageFilter filter,
        CancellationToken cancellationToken)
    {
        var batchSize = writeBuffer.Length;

        if (cancellationToken.IsCancellationRequested || batchSize == 0) return 0;

        await EnsurePartsAsync(filter, cancellationToken);

        var _ = await loader.LoadNewTasksAsync(filter, batchSize, cancellationToken);

        // новых заданий может и не быть... продолжаем обработку старых
        var failures = new List<RentFailure>();
        int rented = await startCmd.ExecuteFill(writeBuffer, lockDuration, filter, failures, cancellationToken);

        if (failures.Count > 0)
        {
            await HandleRentFailuresAsync(failures, filter, cancellationToken).ConfigureAwait(false);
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
            var message = new PgOutboxPoisonMessage
            {
                OutboxId = failure.OutboxId,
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
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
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
                await _failRentedCmd
                    .ExecuteAsync(failure, persistError, filter, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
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

        HashSet<DateTimeOffset> errorDays = errorLogs is null
            ? []
            : [.. errorLogs.Select(context => context.DeliveryResult.CreatedAt.StartOfDay())];

        // Delivery-log and error-log partitions are independent DDL on different tables — run the
        // ensures concurrently instead of awaiting them in sequence (M6).
        Task<int> ensureDelivery = partRepository.EnsureDeliveryPartsAsync(deliveryParts.Values, cancellationToken);
        Task<int> ensureErrors = partRepository.EnsureErrorPartsAsync(errorDays, cancellationToken);
        await Task.WhenAll(ensureDelivery, ensureErrors).ConfigureAwait(false);

        IReadOnlyDictionary<Exception, ErrorInfo> errors = errorLogs is not { Count: > 0 }
            ? ReadOnlyDictionary<Exception, ErrorInfo>.Empty
            : await errorCmd.ExecuteAsync(errorLogs.ToArray(), cancellationToken).ConfigureAwait(false);

        return await finishCmd.ExecuteAsync(messages, errors, filter, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Hands every permanent failure to <see cref="IPgOutboxPoisonHandler"/> before the batch is
    /// finalized and returns only the contexts whose handler chose
    /// <see cref="PgOutboxPoisonAction.Default"/> — those still need the <c>__error$</c> row.
    /// </summary>
    /// <remarks>
    /// The payload is re-serialized with the provider serializer, so the handler sees the same bytes
    /// the message was published with and does not need to know <typeparamref name="TMessage"/>.
    /// </remarks>
    private async Task<List<IOutboxContextOperations<TMessage>>?> InterceptPoisonHandlersAsync<TMessage>(
        List<IOutboxContextOperations<TMessage>> errs,
        CancellationToken cancellationToken)
    {
        List<IOutboxContextOperations<TMessage>>? persist = null;

        foreach (IOutboxContextOperations<TMessage> context in errs)
        {
            ReadOnlyMemory<byte> payload;

            using (var stream = new MemoryStream())
            {
                _serializer.Serialize(stream, context.Payload);
                payload = stream.ToArray();
            }

            var message = new PgOutboxPoisonMessage
            {
                OutboxId = context.OutboxId,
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
                Exception = context.Exception!,
                Payload = payload
            };

            PgOutboxPoisonAction action;

            try
            {
                action = await _poisonHandler.HandleAsync(message, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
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

    public Task<int> ExtendDeliveryAsync(
        TimeSpan lockExpiration,
        OutboxMessageFilter filter,
        CancellationToken cancellationToken)
            => extendCmd.ExecuteAsync(lockExpiration, filter, cancellationToken);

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
/// The provider collaborators of one delivery manager: the payload serializer, the permanent-failure
/// sink, and the optional logger. Bundled so the manager constructor stays inside the analyser's
/// parameter budget; the logger is the only optional member.
/// </summary>
/// <param name="Serializer">Serializer used to hand the raw payload bytes to the poison handler.</param>
/// <param name="PoisonHandler">Sink consulted before a permanent failure is finalized.</param>
/// <param name="FailRentedCommand">Command that finalizes a task whose payload could not be materialized.</param>
/// <param name="Logger">Logger of the manager; <see langword="null"/> keeps logging off for this instance.</param>
internal sealed record OutboxDeliveryEnvironment(
    IOutboxMessageSerializer Serializer,
    IPgOutboxPoisonHandler PoisonHandler,
    IFailRentedCommand FailRentedCommand,
    ILogger<OutboxDeliveryManager>? Logger = null);
