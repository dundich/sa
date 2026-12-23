using Sa.Outbox.Delivery;

namespace Sa.Outbox;

/// <summary>Handles one payload at a time, even when storage returns multiple messages.</summary>
/// <remarks>
/// Successful completion acknowledges the message. An ordinary exception retries this message
/// with backoff. Propagate cancellation and make side effects idempotent across redeliveries.
/// Use <see cref="IBatchConsumer{TMessage}"/> for metadata or explicit delivery outcomes.
/// </remarks>
public interface IConsumer<TMessage> : IConsumer
{
    /// <summary>Processes the payload before the delivery scope ends.</summary>
    ValueTask ConsumeAsync(TMessage message, CancellationToken cancellationToken);
}

/// <summary>
/// Represents a consumer interface for processing Outbox messages of a specific type.
/// </summary>
/// <typeparam name="TMessage">The type of the message being consumed.</typeparam>
public interface IBatchConsumer<TMessage> : IConsumer
{
    /// <summary>
    /// Consumes a collection of Outbox messages.
    /// This method processes the provided messages asynchronously.
    /// </summary>
    /// <param name="settings">The consumer group's configuration snapshot.</param>
    /// <param name="filter">The tenant/part filter the messages were selected by.</param>
    /// <param name="messages">A read-only collection of Outbox contexts containing messages to be consumed.</param>
    /// <param name="cancellationToken">A cancellation token to signal the operation's cancellation.</param>
    /// <returns>A task representing the asynchronous operation.</returns>
    /// <remarks>
    /// The supplied memory and every context in it are owned by the delivery pipeline for the
    /// duration of this call. Once the returned task completes the statuses are persisted and the
    /// contexts are recycled, so a consumer must not retain the memory, a context, or the payload
    /// through them beyond this call.
    /// </remarks>
    ValueTask ConsumeAsync(
        OutboxConsumerSettings settings,
        OutboxMessageFilter filter,
        ReadOnlyMemory<IOutboxContextOperations<TMessage>> messages,
        CancellationToken cancellationToken);
}

/// <summary>
/// Represents a base consumer interface for processing Outbox messages.
/// This interface can be extended by specific consumer implementations.
/// </summary>
public interface IConsumer
{
}
