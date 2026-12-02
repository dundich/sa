using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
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
    private volatile bool _abortedByError;

    // Armed by ExecutionFailed while the failed attempt still owns its retry
    // budget, cleared again as soon as the budget is spent or the attempt
    // succeeds. The RunOnce gate in CanExecute must not stop the loop between
    // two attempts of the *same* run — otherwise IfErrorRetry/ThenXxx would be
    // dead code for a RunOnce job (it would abort after the first failure).
    private volatile bool _retryOwed;

    private volatile JobExecutor? _executor;
    private readonly CancellationTokenSource _shutdownCts = new();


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
            if (_isPaused) return;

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

            CancellationTokenSource cts;

            try
            {
                cts = CancellationTokenSource.CreateLinkedTokenSource(
                    cancellationToken, _shutdownCts.Token);
            }
            catch (ObjectDisposedException)
            {
                // Shutdown() disposed the source between the _disposed check above and this
                // registration. Exit exactly like a cancelled wait: the caller's loop treats it as
                // a stop, not as a fault that would run the job's error policy during teardown.
                throw new OperationCanceledException(cancellationToken);
            }

            using (cts)
            {
                try
                {
                    await waiters.Task.WaitAsync(cts.Token);
                }
                catch (OperationCanceledException)
                {
                    // WaitAsync throws TaskCanceledException (a subclass) —
                    // normalize to the plain OCE the caller's loop expects.
                    throw new OperationCanceledException(cancellationToken);
                }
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
        // DbContext, a connection) for the whole wait. See EnsureExecutor.
        if (_context.NumRuns == 0) _context.CreatedAt = timeProvider.GetUtcNow();
        _context.NumRuns++;
    }

    /// <summary>
    /// Opens the run's DI scope the first time the job actually executes. Every later
    /// iteration of the same run reuses it (and the resolved job instance), so the cost is
    /// paid once per run — but not one moment earlier than necessary.
    /// </summary>
    private void EnsureExecutor()
    {
        if (_executor is not null) return;

        var executor = new JobExecutor(settings, interceptorSettings, scopeFactory);

        _context.ServiceProvider = executor.ServiceProvider;
        _executor = executor;
    }

    public void Shutdown()
    {
        if (_disposed) return;

        _disposed = true;
        _shutdownCts.Cancel();

        // Complete the pause gate so a waiter parked on it can exit;
        // waiters that observe the _shutdownCts cancellation first
        // leave via the linked-token OCE instead.
        TaskCompletionSource<bool>? waiters;
        lock (_pauseSync)
        {
            waiters = _pauseWaiters;
            _pauseWaiters = null;
        }
        waiters?.TrySetResult(true);

        _context.ServiceProvider = NullJobServices.Instance;
        _executor?.Dispose();
        _shutdownCts.Dispose();
    }

    public async ValueTask<CanJobExecuteResult> CanExecuteAsync(CancellationToken cancellationToken)
    {
        if (_abortedByError)
            return CanJobExecuteResult.Abort;

        if (settings.Properties.IsRunOnce == true
            && _context.NumIterations > 0
            && !_retryOwed)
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

        EnsureExecutor();

        return _executor!.ExecuteAsync(_context, cancellationToken);
    }

    public void ExecutionCompleted()
    {
        _context.CompletedIterations++;
        _context.FailedRetries = 0;
        _retryOwed = false;
    }

    public void ExecutionFailed(Exception exception)
    {
        // Increment first: the snapshot attached to the JobException must describe the
        // context *including* this failure (LastError is assigned afterwards on purpose —
        // JobSnapshot.LastErrorMessage is documented as the previous failure).
        _context.FailedIterations++;

        JobException error = new(_context, exception);
        _context.LastError = error;
        _retryOwed = false;

        IJobErrorHandling errorHandling = settings.ErrorHandling;

        if (errorHandling.HasSuppressError
            && errorHandling.SuppressError?.Invoke(exception) == true)
        {
            LogJobWasSuppressed(
                _context.Logger,
                _context.JobName,
                exception.GetType().Name,
                exception.Message);
            return;
        }

        int retryCount = errorHandling.RetryCount ?? JobErrorHandling.Default.RetryCount;

        // Track retry count. The scheduler decides whether to re-enqueue the job
        // based on FailedRetries < RetryCount.
        if (_context.FailedRetries < retryCount)
        {
            _context.FailedRetries++;
            _retryOwed = true;
            LogFailedRetryAttempts(
                _context.Logger,
                _context.JobName,
                _context.FailedRetries,
                retryCount,
                exception.GetType().Name,
                exception.Message);
            return;
        }

        // All retries exhausted — delegate to the registered error handler.
        // Returning normally means the global handler consumed the error and
        // the job continues; throwing means the configured action was applied
        // (abort job / stop all jobs / close application) and this job must stop.
        //
        // The handler receives the ORIGINAL exception: retry/suppress already see it,
        // and the wrapped JobException (with its ContextSnapshot) stays available as
        // IJobContext.LastError.
        //
        // A keyed (named) schedule registers its handler keyed: the job scope can resolve it
        // because the schedule key was stamped onto the merged JobSettings.
        //
        // Resolution is separated from handling: a handler whose *factory* throws cannot
        // apply the policy at all, so the job is aborted (same contract as a throwing
        // handler) but the failure is logged — otherwise the job just stops and nobody
        // learns that the configured action was silently bypassed.
        string? scheduleKey = (settings as JobSettings)?.ScheduleKey;

        // The run's scope is opened on the first execution (see EnsureExecutor). A failure
        // that happens before that — a throwing timing, a failed pause gate — still has to
        // apply the configured policy, so it gets a scope of its own for as long as the
        // handling takes.
        IServiceScope? transientScope = null;

        if (_executor is null)
        {
            transientScope = scopeFactory.CreateScope();
            _context.ServiceProvider = transientScope.ServiceProvider;
        }

        try
        {
            IJobErrorHandler? errorHandler;

            try
            {
                errorHandler = scheduleKey is null
                    ? _context.ServiceProvider.GetService<IJobErrorHandler>()
                    : _context.ServiceProvider.GetKeyedService<IJobErrorHandler>(scheduleKey);
            }
            catch (Exception ex)
            {
                LogErrorHandlerUnavailable(
                    _context.Logger,
                    _context.JobName,
                    ex.GetType().Name,
                    ex.Message);
                _abortedByError = true;
                return;
            }

            try
            {
                errorHandler?.HandleError(_context, exception);
            }
            catch
            {
                // DoHandleError always rethrows to signal "the configured action was applied".
                _abortedByError = true;
                return;
            }

            // The handler consumed the error and the job continues. The retry budget
            // belongs to one failure, so it is reset here: leaving it at RetryCount would
            // make every later failure skip its retries and go straight to the handler for
            // the rest of the slot's life.
            _context.FailedRetries = 0;
        }
        finally
        {
            if (transientScope is not null)
            {
                _context.ServiceProvider = NullJobServices.Instance;
                transientScope.Dispose();
            }
        }
    }


    [LoggerMessage(
        EventId = 401,
        Level = LogLevel.Warning,
        Message = "[{JobName}] the error: {Type} “{Error}” on job was suppressed to continue.")]
    static partial void LogJobWasSuppressed(ILogger logger, string jobName, string type, string error);

    [LoggerMessage(
        EventId = 402,
        Level = LogLevel.Warning,
        Message = "[{JobName}] {FailedRetryAttempts} out of {RetryCount} reps when the job failed due to an error: {Type} “{Error}”")]
    static partial void LogFailedRetryAttempts(
        ILogger logger, string jobName, int failedRetryAttempts, int retryCount, string type, string error);

    [LoggerMessage(
        EventId = 403,
        Level = LogLevel.Error,
        Message = "[{JobName}] the job error handler could not be resolved — the configured error policy was NOT applied: {Type} “{Error}”")]
    static partial void LogErrorHandlerUnavailable(ILogger logger, string jobName, string type, string error);

    public void Dispose() => Shutdown();
}
