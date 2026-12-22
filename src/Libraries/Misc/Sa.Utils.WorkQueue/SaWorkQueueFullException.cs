namespace Sa.Utils.WorkQueue;

/// <summary>
/// Thrown by <see cref="ISaWorkChannel{TInput}.EnqueueAsync(TInput, CancellationToken)"/> or <see cref="ISaWorkChannel{TInput}.EnqueueManyAsync(IEnumerable{TInput}, CancellationToken)"/>
/// when a full buffer triggers <see cref="SaEnqueueStrategy.Throw"/> or a waiting write exceeds
/// <see cref="ISaWorkChannel{TInput}.MaxPendingWriters"/>.
/// </summary>
/// <remarks>
/// The details (<see cref="QueueCapacity"/>, <see cref="QueuedCount"/>, <see cref="ItemDisplayName"/>,
/// <see cref="AcceptedCount"/>, <see cref="TotalCount"/>) are populated only when the queue itself
/// raises the exception. An instance created through the public constructors carries a custom or
/// default message and no queue details — do not read the numeric properties as "the buffer was empty".
/// </remarks>
public class SaWorkQueueFullException : Exception
{
    /// <summary>Initializes a new instance with the default message.</summary>
    public SaWorkQueueFullException()
        : base("The work queue buffer is full.")
    {
    }

    /// <summary>Initializes a new instance with a custom message.</summary>
    public SaWorkQueueFullException(string message)
        : base(message)
    {
    }

    internal SaWorkQueueFullException(int queueCapacity, int queuedCount, string itemDisplayName)
        : base($"The work queue buffer is full ({queuedCount}/{queueCapacity}); item '{itemDisplayName}' was not enqueued.")
    {
        QueueCapacity = queueCapacity;
        QueuedCount = queuedCount;
        ItemDisplayName = itemDisplayName;
    }

    internal SaWorkQueueFullException(int queueCapacity, int queuedCount, int acceptedCount, int totalCount)
        : base($"The work queue buffer became full ({queuedCount}/{queueCapacity}) after accepting {acceptedCount} of {totalCount} items.")
    {
        QueueCapacity = queueCapacity;
        QueuedCount = queuedCount;
        AcceptedCount = acceptedCount;
        TotalCount = totalCount;
    }

    internal SaWorkQueueFullException(int capacity, int queued, int accepted, int attempted, int limit)
        : base($"The work queue has reached its limit of {limit} pending writers.")
    {
        QueueCapacity = capacity;
        QueuedCount = queued;
        if (attempted > 0)
        {
            AcceptedCount = accepted;
            TotalCount = attempted;
        }
    }

    /// <summary>Gets the capacity of the queue buffer.</summary>
    public int QueueCapacity { get; init; }

    /// <summary>Gets the number of items in the buffer when the failure was raised (equal to <see cref="QueueCapacity"/> when full).</summary>
    public int QueuedCount { get; init; }

    /// <summary>Gets the display name for the Throw strategy (single-item <see cref="ISaWorkChannel{TInput}.EnqueueAsync(TInput, CancellationToken)"/> only).</summary>
    public string? ItemDisplayName { get; init; }

    /// <summary>Gets the number of items accepted before the buffer became full (<see cref="ISaWorkChannel{TInput}.EnqueueManyAsync(IEnumerable{TInput}, CancellationToken)"/> only).</summary>
    public int? AcceptedCount { get; init; }

    /// <summary>
    /// Gets the total number of items attempted when the failure was raised
    /// (<see cref="ISaWorkChannel{TInput}.EnqueueManyAsync(IEnumerable{TInput}, CancellationToken)"/> only). For a lazy enumerable this is
    /// <see cref="AcceptedCount"/> plus the item that could not be enqueued; items later in
    /// the collection were never enumerated.
    /// </summary>
    public int? TotalCount { get; init; }
}
