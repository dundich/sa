namespace Sa.Utils.WorkQueue;

/// <inheritdoc cref="ISaWorkChannel{TInput,TResult}"/>
public sealed partial class SaWorkChannel<TInput, TResult> : ISaWorkChannel<TInput, TResult>
{
    private readonly Lock _sync = new();
    private readonly HashSet<Request> _requests = [];
    private readonly SaWorkChannel<Request> _pool;
    private readonly Func<TInput, CancellationToken, Task<TResult>> _processor;
    private readonly TimeProvider _clock;
    private readonly Lazy<Task> _shutdown;
    private bool _stopped;

    /// <summary>Create a result queue. Settings are snapshotted. Each request always observes caller cancellation.
    /// Both Skip and Throw report a full buffer with SaWorkQueueFullException.</summary>
    public SaWorkChannel(Func<TInput, CancellationToken, Task<TResult>> processor,
        SaWorkQueueSettings? settings = null, TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(processor);
        settings ??= new();
        _processor = processor;
        _shutdown = new(ShutdownCoreAsync);
        _clock = timeProvider ?? TimeProvider.System;
        _pool = new SaWorkChannel<Request>(new SaWorkQueueOptions<Request>
        {
            Processor = new DelegatingWork<Request>(ProcessAsync),
            QueueCapacity = settings.QueueCapacity,
            MaxPendingWriters = settings.MaxPendingWriters,
            ConcurrencyLimit = settings.ConcurrencyLimit,
            MaxConcurrency = settings.MaxConcurrency,
            SingleWriter = settings.SingleWriter,
            EnqueueStrategy = settings.EnqueueStrategy == SaEnqueueStrategy.Skip ? SaEnqueueStrategy.Throw : settings.EnqueueStrategy,
            ReaderCancelMode = settings.ReaderCancelMode,
            ReaderCancellationOrder = settings.ReaderCancellationOrder,
            ShutdownTimeout = settings.ShutdownTimeout,
            ProducerCancellation = settings.ProducerCancellation,
            TimeProvider = _clock,
            StatusChanged = static (request, result) => request.OnStatus(result),
            HandleItemFaulted = static (_, _) => SaExecutionErrorStrategy.Continue
        });
    }

    /// <inheritdoc/>
    public bool IsEnabled => !Volatile.Read(ref _stopped) && _pool.IsEnabled;

    /// <inheritdoc/>
    public int ConcurrencyLimit
    {
        get => _pool.ConcurrencyLimit;
        set => _pool.ConcurrencyLimit = value;
    }

    /// <inheritdoc/>
    public int MaxConcurrency => _pool.MaxConcurrency;

    /// <inheritdoc/>
    public void PauseProcessing() => ConcurrencyLimit = 0;

    /// <inheritdoc/>
    public void ResumeProcessing() => _pool.ResumeProcessing();

    /// <inheritdoc/>
    public int QueueTasks => _pool.QueueTasks;

    /// <inheritdoc/>
    public int AvailableCapacity => _pool.AvailableCapacity;

    /// <inheritdoc/>
    public SaWorkPoolState PoolState => _pool.PoolState;

    /// <inheritdoc/>
    public Task WaitForIdleAsync(bool failIfNoProgress = false, CancellationToken cancellationToken = default)
        => _pool.WaitForIdleAsync(failIfNoProgress, cancellationToken);

    /// <inheritdoc/>
    public Task<TResult> ExecuteAsync(TInput input, TimeSpan? startTimeout = null, CancellationToken cancellationToken = default)
    {
        ValidateStartTimeout(startTimeout);
        return Submit(new Request(input, cancellationToken), startTimeout, cancellationToken);
    }

    private static void ValidateStartTimeout(TimeSpan? startTimeout)
    {
        if (startTimeout is { } delay && delay != Timeout.InfiniteTimeSpan && !QueueTimeout.IsValid(delay))
            throw new ArgumentOutOfRangeException(nameof(startTimeout));
    }

    private Task<TResult> Submit(Request request, TimeSpan? startTimeout, CancellationToken cancellationToken)
    {
        lock (_sync)
        {
            if (_stopped) throw new InvalidOperationException("The work queue has stopped.");
            _requests.Add(request);
            var operation = ExecuteCoreAsync(request, startTimeout, cancellationToken);
            request.Operation = operation;
            return operation;
        }
    }

    private async Task<TResult> ExecuteCoreAsync(Request request, TimeSpan? startTimeout, CancellationToken cancellationToken)
    {
        try
        {
            using var timeout = startTimeout is { } delay && delay != Timeout.InfiniteTimeSpan
                ? new CancellationTokenSource(delay, _clock) : null;
            request.Deadline = timeout;
            using var linked = timeout is null ? null : CancellationTokenSource.CreateLinkedTokenSource(timeout.Token, cancellationToken);
            var admission = linked?.Token ?? cancellationToken;
            using var registration = admission.UnsafeRegister(static state => ((Request)state!).CancelWait(), request);
            try
            {
                var write = _pool.EnqueueAsync(request, admission, cancellationToken);
                if (request is BatchRequest item)
                    await item.ShareAdmission(write).ConfigureAwait(false);
                else
                    await write.ConfigureAwait(false);
            }
            catch (Exception error)
            {
                request.Reject(error);
            }
            return await request.Completion.Task.ConfigureAwait(false);
        }
        finally
        {
            lock (_sync) _requests.Remove(request);
        }
    }

    private async Task ProcessAsync(Request request, CancellationToken cancellationToken)
    {
        // A shutdown snapshot must not race a reader claiming a buffered request.
        lock (_sync)
        {
            if (_stopped || !request.TryStart()) return;
        }
        cancellationToken.ThrowIfCancellationRequested();
        var result = await _processor(request.Input, cancellationToken).ConfigureAwait(false);
        request.Completion.TrySetResult(result);
    }

    /// <inheritdoc/>
    public Task ShutdownAsync() => _shutdown.Value;

    private async Task ShutdownCoreAsync()
    {
        Request[] requests;
        lock (_sync)
        {
            Volatile.Write(ref _stopped, true);
            requests = [.. _requests];
            foreach (var request in requests) request.StopWaiting();
        }

        await _pool.ShutdownAsync().ConfigureAwait(false);
        // The pool bounds shutdown even when a processor ignores its token.
        foreach (var request in requests) request.FinishShutdown();
        await Task.WhenAll(requests.Select(static request => request.Operation))
            .ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
    }

    /// <inheritdoc/>
    public async ValueTask DisposeAsync()
    {
        await ShutdownAsync().ConfigureAwait(false);
        await _pool.DisposeAsync().ConfigureAwait(false);
    }
}
