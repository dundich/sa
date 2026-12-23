using Microsoft.Extensions.DependencyInjection;
using Sa.Schedule.Settings;

namespace Sa.Schedule.Engine;


/// <summary>
/// job lifecycly controller with context
/// </summary>
internal sealed partial class JobController(
    int index,
    IJobSettings settings,
    IInterceptorSettings interceptorSettings,
    IServiceScopeFactory scopeFactory,
    TimeProvider timeProvider) : IJobController, IDisposable
{

    private readonly JobContext _context = new(settings);

    // Pause gate: _isPaused is the single source of truth and is only read
    // and written under _pauseSync, so the "am I paused" decision is atomic
    // with respect to Pause/Resume. While paused, _pauseWaiters holds the
    // TaskCompletionSource that WaitIfPaused awaits — the await YIELDS
    // instead of blocking the calling thread: a reader is spawned
    // synchronously by the queue (LaunchReader, on the caller's thread) and
    // runs the loop on that thread until the first real yield, so a
    // thread-blocking gate would deadlock the very call that Resumes the
    // controller next.
    private readonly Lock _pauseSync = new();
    private volatile bool _isPaused;
    private volatile TaskCompletionSource<bool>? _pauseWaiters;

    private volatile bool _disposed;
    private int _shutdownState;
    private volatile bool _abortedByError;

    private volatile JobExecutor? _executor;


    public int Index => index;
    public bool IsPaused => _isPaused;
    public bool AbortedByError => _abortedByError;


    public async ValueTask WaitToRunAsync(CancellationToken cancellationToken)
    {
        if (_disposed) return;

        if (_context.NumRuns == 0
            && settings.Properties.InitialDelay is { } delay
            && delay != TimeSpan.Zero)
        {
            await JobDelay.WaitAsync(delay, timeProvider, cancellationToken);
        }
    }


    public void Pause()
    {
        if (_disposed) return;

        lock (_pauseSync)
        {
            if (_disposed || _isPaused) return;

            _isPaused = true;
            _pauseWaiters = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }
    }

    public void Resume()
    {
        if (_disposed) return;

        lock (_pauseSync)
        {
            if (!_isPaused) return;

            _isPaused = false;
            var waiters = _pauseWaiters;
            _pauseWaiters = null;
            waiters?.TrySetResult(true);
        }
    }

    public async ValueTask WaitIfPausedAsync(CancellationToken cancellationToken)
    {
        // Fast path for the ordinary running iteration: no lock when the slot is not paused.
        // A Pause() that lands just after this check takes effect on the next iteration, which
        // is exactly the guarantee the locked check provided.
        if (_disposed) throw new OperationCanceledException(cancellationToken);
        if (!_isPaused) return;

        while (true)
        {
            if (_disposed) throw new OperationCanceledException(cancellationToken);

            bool paused;
            TaskCompletionSource<bool>? waiters;

            lock (_pauseSync)
            {
                paused = _isPaused;
                waiters = _pauseWaiters;
            }

            if (!paused) return;

            // (paused, no waiters) is only reachable after Shutdown tore the
            // gate down — same exit as a cancelled wait.
            if (waiters is null) throw new OperationCanceledException(cancellationToken);

            try
            {
                await waiters.Task.WaitAsync(cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw new OperationCanceledException(cancellationToken);
            }

            // Woken by a resume — re-check the state: the job may have been
            // re-paused (or shut down) while we were waiting.
        }
    }

    public void Start()
    {
        if (_disposed) return;

        // The DI scope is opened on the first execution, not here: a slot that is started
        // for a job firing hours from now would otherwise pin its scoped services (a
        // DbContext, a connection) for the whole wait. See ExecuteFirstAsync.
        if (_context.NumRuns == 0) _context.CreatedAt = timeProvider.GetUtcNow();
        _context.NumRuns++;
    }

    /// <summary>
    /// Opens the run's DI scope the first time the job actually executes. Every later
    /// iteration of the same run reuses it (and the resolved job instance), so the cost is
    /// paid once per run — but not one moment earlier than necessary.
    /// </summary>
    private async Task ExecuteFirstAsync(CancellationToken cancellationToken)
    {
        var executor = await JobExecutor.CreateAsync(settings, interceptorSettings, scopeFactory).ConfigureAwait(false);
        bool publish;
        lock (_pauseSync)
        {
            publish = !_disposed;
            if (publish)
            {
                _context.ServiceProvider = executor.ServiceProvider;
                _executor = executor;
            }
        }

        if (!publish)
        {
            await executor.DisposeAsync().ConfigureAwait(false);
            throw new OperationCanceledException(cancellationToken);
        }

        await executor.ExecuteAsync(_context, cancellationToken).ConfigureAwait(false);
    }

    public void Shutdown()
    {
        try
        {
            StopController()?.Dispose();
        }
        catch (Exception ex)
        {
            throw new AggregateException("The job controller failed to shut down cleanly.", ex);
        }
    }

    public async ValueTask ShutdownAsync()
    {
        if (StopController() is { } executor)
        {
            await executor.DisposeAsync().ConfigureAwait(false);
        }
    }

    private JobExecutor? StopController()
    {
        if (Interlocked.Exchange(ref _shutdownState, 1) != 0) return null;
        lock (_pauseSync)
        {
            _disposed = true;
            // Waiters re-check disposal after waking. No per-wait linked source is needed.
            _pauseWaiters?.TrySetResult(true);
            _pauseWaiters = null;
            _context.ServiceProvider = NullJobServices.Instance;
            var executor = _executor;
            _executor = null;
            return executor;
        }
    }

    public async ValueTask<CanJobExecuteResult> CanExecuteAsync(CancellationToken cancellationToken)
    {
        if (_abortedByError)
            return CanJobExecuteResult.Abort;

        if (settings.Properties.IsRunOnce == true
            && _context.NumIterations > 0)
        {
            return CanJobExecuteResult.Abort;
        }

        if (_context.NumIterations == 0 && settings.Properties.Immediate == true)
        {
            // The immediate first run skips the timing wait, but the context stack must
            // still receive this iteration's snapshot — otherwise the first entry is
            // missing from every Immediate job's history.
            PushStackSnapshot();
            return CanJobExecuteResult.Ok;
        }

        IJobTiming? timing = settings.Properties.Timing;

        if (timing != null)
        {
            DateTimeOffset now = timeProvider.GetUtcNow();

            DateTimeOffset? next = timing.GetNextOccurrence(now);

            if (!next.HasValue)
                return CanJobExecuteResult.Abort;

            TimeSpan delay = next.Value - now;

            if (delay.TotalMilliseconds > 0)
            {
                await JobDelay.WaitAsync(delay, timeProvider, cancellationToken);
            }
        }

        PushStackSnapshot();

        return !cancellationToken.IsCancellationRequested
            ? CanJobExecuteResult.Ok
            : CanJobExecuteResult.Abort;
    }

    private void PushStackSnapshot()
    {
        int stackSize = settings.Properties.ContextStackSize.GetValueOrDefault();

        if (stackSize > 0)
        {
            if (_context.Stack.Count == stackSize) _context.Stack.Dequeue();
            _context.Stack.Enqueue(_context.ToSnapshot());
        }
    }

    public Task ExecuteAsync(CancellationToken cancellationToken)
    {
        _context.NumIterations++;
        _context.ExecuteAt = timeProvider.GetUtcNow();

        ObjectDisposedException.ThrowIf(_disposed, this);
        return _executor is { } executor
            ? executor.ExecuteAsync(_context, cancellationToken)
            : ExecuteFirstAsync(cancellationToken);
    }

    public void ExecutionCompleted()
    {
        _context.CompletedIterations++;
    }

}
