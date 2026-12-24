using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Sa.Outbox.Delivery;
using Sa.Outbox.Redis.Commands;
using Sa.Outbox.Redis.Configuration;
using Sa.Outbox.Redis.Poison;
using Sa.Outbox.Serialization;
using StackExchange.Redis;

namespace Sa.Outbox.Redis.Services;

/// <summary>
/// Applies the outcome of one rented batch: acknowledges successes, leaves retryable results in the
/// pending entries list and hands permanent failures to <see cref="IRedisOutboxPoisonHandler"/>.
/// </summary>
/// <remarks>
/// A stale worker cannot acknowledge or count entries reclaimed by another consumer.
/// Retries remain pending for the next claim.
/// </remarks>
internal sealed partial class FinishDeliveryCommand(
    IDatabase database,
    RedisOutboxSettings settings,
    IRedisOutboxPoisonHandler poisonHandler,
    IOutboxMessageSerializer serializer,
    ILogger<FinishDeliveryCommand>? logger = null)
{
    private readonly ILogger _logger = logger ?? NullLogger<FinishDeliveryCommand>.Instance;

    public async Task<int> ExecuteAsync<TMessage>(
        ReadOnlyMemory<IOutboxContextOperations<TMessage>> messages,
        OutboxMessageFilter filter,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (messages.IsEmpty) return 0;

        RedisKey streamKey = settings.KeySettings.StreamKey(filter.TenantId, filter.Part, filter.PayloadType);

        List<OwnedEntries.Outcome> outcomes = new(messages.Length);

        for (int i = 0; i < messages.Length; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            IOutboxContextOperations<TMessage> context = messages.Span[i];
            RedisValue streamId = RedisStreamId.ToStreamId(context.RentToken);

            if (streamId.IsNull)
                continue;

            Outcome outcome = Outcome.Of(context);

            if (outcome.Kind == OutcomeKind.Permanent)
            {
                RedisOutboxPoisonMessage poison = RedisOutboxPoisonMessageFactory.FromContext(
                    context,
                    filter,
                    OutboxPayloadCodec.Serialize(serializer, context.Payload));

                try
                {
                    await poisonHandler.HandleAsync(poison, cancellationToken).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    // Leave the entry pending: the outcome was not persisted anywhere, so
                    // acknowledging it would lose the message.
                    LogPoisonHandlerFailed(_logger, poison.PayloadType, poison.PayloadId, ex);
                    continue;
                }
            }

            outcomes.Add(new(streamId, outcome.Kind != OutcomeKind.Retryable));
        }

        return await OwnedEntries.FinishAsync(database, streamKey, filter, outcomes, cancellationToken).ConfigureAwait(false);
    }

    [LoggerMessage(
        EventId = 8203,
        Level = LogLevel.Error,
        Message = "Redis Outbox poison handler failed for {PayloadType}/{PayloadId}; the entry is left pending and will be claimed again.")]
    static partial void LogPoisonHandlerFailed(ILogger logger, string payloadType, string payloadId, Exception exception);

    private enum OutcomeKind
    {
        Settled = 0,
        Retryable = 1,
        Permanent = 2,
    }

    private readonly record struct Outcome(OutcomeKind Kind)
    {
        public static Outcome Of(IOutboxContext context)
        {
            DeliveryStatusCode code = context.DeliveryResult.Code;

            if (code.IsError())
                return new Outcome(OutcomeKind.Permanent);

            if (code.IsWarning() || code.IsPostponed() || code.IsRetry() || code.IsPending())
                return new Outcome(OutcomeKind.Retryable);

            return new Outcome(OutcomeKind.Settled);
        }
    }
}
