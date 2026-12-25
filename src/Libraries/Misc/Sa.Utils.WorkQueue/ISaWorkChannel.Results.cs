namespace Sa.Utils.WorkQueue;

/// <summary>A bounded work queue returning one result per invocation.</summary>
/// <typeparam name="TInput">Input passed to the processor.</typeparam>
/// <typeparam name="TResult">Value returned by the processor.</typeparam>
public interface ISaWorkChannel<TInput, TResult> : IAsyncDisposable
{
    /// <summary>Wait for the result of this request. A processor failure affects only this request.</summary>
    /// <param name="input">The value to process.</param>
    /// <param name="startTimeout">Maximum wait for admission and processor start. Null or infinite disables the timer.</param>
    /// <param name="cancellationToken">Cancels waiting or requests cooperative cancellation after start.</param>
    /// <exception cref="TimeoutException">The start deadline elapsed or shutdown stopped waiting for an active handler.</exception>
    /// <exception cref="SaWorkQueueFullException">The queue refused the request.</exception>
    Task<TResult> ExecuteAsync(TInput input, TimeSpan? startTimeout = null, CancellationToken cancellationToken = default);

    /// <summary>Whether the queue is accepting requests.</summary>
    bool IsEnabled { get; }

    /// <summary>Target number of readers. Set to zero to pause.</summary>
    int ConcurrencyLimit { get; set; }

    /// <summary>Physical work count including pending writes and abandoned entries until read or drained.</summary>
    int QueueTasks { get; }

    /// <summary>Number of free places in the channel buffer.</summary>
    int AvailableCapacity { get; }

    /// <summary>Current state of the reader pool.</summary>
    SaWorkPoolState PoolState { get; }

    /// <summary>Wait for the underlying pool to drain. A paused queue cannot make progress.</summary>
    Task WaitForIdleAsync(bool failIfNoProgress = false, CancellationToken cancellationToken = default);

    /// <summary>Close admission, cancel pending work and request cancellation of running work.</summary>
    Task ShutdownAsync();
}
