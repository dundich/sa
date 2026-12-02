using Sa.Extensions;

namespace Sa.Outbox.Delivery;

/// <summary>
/// Delivers a batch of messages with error handling and retry mechanisms
/// </summary>
internal sealed class DeliveryCourier(
    IDeliveryLifetimeInvoker processor,
     IDeliveryBackoffStrategy? backoffStrategy = null) : IDeliveryCourier
{

    private readonly IDeliveryBackoffStrategy _backoffStrategy = backoffStrategy ?? ExponentialDeliveryBackoffStrategy.Shared;

    /// <summary>
    /// Asynchronous method to deliver messages
    /// </summary>
    public async ValueTask<int> Deliver<TMessage>(
        OutboxConsumerSettings settings,
        OutboxMessageFilter filter,
        ReadOnlyMemory<IOutboxContextOperations<TMessage>> messages,
        CancellationToken cancellationToken)
    {
        if (messages.IsEmpty) return 0;

        try
        {
            await processor.ConsumeInScope(settings, filter, messages, cancellationToken).ConfigureAwait(false);
        }
        // Shutdown is not a delivery outcome. `IsCritical()` (below) does not cover
        // OperationCanceledException, so without this filter a stop landing inside `Consume` was
        // turned into Warn(backoff) on every untouched message — burning a delivery attempt (and,
        // at the limit, dead-lettering a batch that was never actually attempted) purely because
        // the host was stopping. A consumer's *own* timeout is a different thing and still falls
        // through to the generic handler: that one is a real failure of the attempt.
        catch (OperationCanceledException ex) when (cancellationToken.IsCancellationRequested)
        {
            // Re-thrown with the cycle's own token on purpose: Sa.Schedule recognises a stop by
            // `ex.CancellationToken == cancellationToken` and silently ends the run, while a
            // consumer-internal linked token would read as a job failure and trip the error policy.
            throw new OperationCanceledException(ex.Message, ex, cancellationToken);
        }
        catch (Exception ex) when (!ex.IsCritical()) // Handle non-critical exceptions
        {
            HandleError(ex, messages.Span);
        }

        return DeliveryOutcomePolicy.PostHandle(messages.Span, settings.MaxDeliveryAttempts);
    }


    // Method to handle errors during message delivery
    private void HandleError<TMessage>(Exception error, ReadOnlySpan<IOutboxContextOperations<TMessage>> messages)
    {
        foreach (IOutboxContextOperations<TMessage> message in messages)
        {
            if (message.DeliveryResult.Code.IsPending())
            {
                var attempt = message.DeliveryInfo.Attempt + 1;
                var backoff = _backoffStrategy.GetBackoff(attempt);

                message.Warn(
                    error,
                    postpone: backoff);
            }
        }
    }
}
