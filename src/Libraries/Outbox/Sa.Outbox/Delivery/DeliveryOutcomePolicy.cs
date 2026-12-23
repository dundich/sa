using System.Runtime.CompilerServices;

namespace Sa.Outbox.Delivery;

/// <summary>
/// The status policy applied after a consumer returns: dead-letter an exhausted retryable failure,
/// leave a consumer-decided status alone, and treat an untouched message as an implicit success.
/// <para>
/// Pure static functions on purpose: this runs once per message of every delivered batch, so it must
/// not become a virtual call or a container-resolved service. It is separated from
/// <see cref="DeliveryCourier"/> so the policy can be tested and changed without touching the
/// invocation/exception path.
/// </para>
/// </summary>
internal static class DeliveryOutcomePolicy
{
    internal static void Retry<TMessage>(IOutboxContextOperations<TMessage> message, Exception error,
        IDeliveryBackoffStrategy backoff)
        => message.Warn(error, postpone: backoff.GetBackoff(message.DeliveryInfo.Attempt + 1));

    /// <summary>
    /// Post-processes message statuses after consumption.
    ///
    /// Rules:
    ///   1. Messages left in a retryable warning state (Warn) that have exhausted
    ///      <c>MaxDeliveryAttempts</c> are marked as permanent errors (ErrorMaxAttempts) so they
    ///      stop being retried. This check must run BEFORE the "already handled" short-circuit,
    ///      otherwise a permanently failing message would be retried forever.
    ///   2. Messages already marked by the consumer (Ok, Created, Warn, Error, etc.) are left
    ///      untouched — their status reflects the consumer's decision.
    ///   3. Messages still in Pending state are auto-marked as Ok (the consumer didn't touch them,
    ///      meaning no exception was thrown → implicit success).
    ///
    /// Returns the number of messages handled, regardless of the status each one ended up in.
    /// </summary>
    public static int PostHandle<TMessage>(
        ReadOnlySpan<IOutboxContextOperations<TMessage>> messages,
        int maxDeliveryAttempts)
    {
        foreach (var message in messages)
        {
            // Retryable failure that ran out of attempts → dead letter. Checked first,
            // otherwise the short-circuit below would skip it and retry forever.
            if (IsAttemptsError(message, maxDeliveryAttempts))
            {
                message.ErrorMaxAttempts();
                continue;
            }

            // Consumer didn't touch this message — treat as success. Anything else was already
            // decided by the consumer and is left alone.
            if (message.DeliveryResult.Code.IsPending())
                message.Ok();
        }

        return messages.Length;
    }

    /// <summary>
    /// Check if the message should be marked as a permanent error: it is in a retryable
    /// warning state and has run out of delivery attempts.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsAttemptsError(IOutboxContext message, int maxDeliveryAttempts)
        => message.DeliveryResult.Code.IsWarning()
            && message.DeliveryInfo.Attempt + 1 > maxDeliveryAttempts;
}
