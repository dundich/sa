namespace Sa.Utils.WorkQueue;

/// <summary>A bounded work queue returning one result per invocation.</summary>
/// <typeparam name="TInput">Input passed to the processor.</typeparam>
/// <typeparam name="TResult">Value returned by the processor.</typeparam>
public interface ISaWorkChannel<TInput, TResult> : ISaWorkQueueControl, IAsyncDisposable
{
    /// <summary>Wait for the result of this request. A processor failure affects only this request.</summary>
    /// <param name="input">The value to process.</param>
    /// <param name="startTimeout">Maximum wait for admission and processor start. Null or infinite disables the timer.</param>
    /// <param name="cancellationToken">Cancels waiting or requests cooperative cancellation after start.</param>
    /// <exception cref="TimeoutException">The start deadline elapsed or shutdown stopped waiting for an active handler.</exception>
    /// <exception cref="SaWorkQueueFullException">The queue refused the request.</exception>
    Task<TResult> ExecuteAsync(TInput input, TimeSpan? startTimeout = null, CancellationToken cancellationToken = default);

    /// <summary>Submit a batch, waiting for buffer space independently of results. Return values in input order.</summary>
    /// <param name="inputs">Keep the memory valid and unchanged until the call completes.</param>
    /// <param name="startTimeout">Per-item deadline from submission to start, including admission.</param>
    /// <param name="cancellationToken">Cancels submission and requests cancellation of active work.</param>
    /// <remarks>Processor faults do not stop submission. Admission failure cancels unstarted batch items.
    /// All submitted calls settle before this method returns. A batch is not atomic.</remarks>
    Task<TResult[]> ExecuteManyAsync(ReadOnlyMemory<TInput> inputs, TimeSpan? startTimeout = null,
        CancellationToken cancellationToken = default);

    /// <summary>Physical work count including pending writes and abandoned entries until read or drained.</summary>
    int QueueTasks { get; }

    /// <summary>Number of free places in the channel buffer.</summary>
    int AvailableCapacity { get; }

    /// <summary>Wait for the underlying pool to drain. A paused queue cannot make progress.</summary>
    Task WaitForIdleAsync(bool failIfNoProgress = false, CancellationToken cancellationToken = default);
}
