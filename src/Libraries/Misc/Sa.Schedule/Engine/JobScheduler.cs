using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Primitives;
using Sa.Utils.WorkQueue;

namespace Sa.Schedule.Engine;

internal sealed partial class JobScheduler : IJobScheduler
{
    private readonly static IChangeToken NoneChangeToken
        = new CancellationChangeToken(CancellationToken.None);

    private readonly Lock _lock = new();

    private CancellationTokenSource _stoppingTokenSource = new();

    private bool? _started = false;

    private bool _disposed;

    // Set when a RunOnce job ran its single iteration to a natural end (no
    // error abort). Per the RunOnce contract ("stop permanently") the job must
    // not start again, so Start() consults this. Read/written under _lock.
    private bool _runOnceCompleted;

    // Set when Stop() lands while a Start() is still in flight. Start()'s
    // completion consumes the flag and treats the start as failed, so the stop
    // request is never silently dropped.
    private bool _stopRequested;

    // Set when the job's loop ended (RunOnce completion, unsatisfiable schedule,
    // error abort) while a Start() is still spawning its slots. Start() consumes
    // them: the start itself still succeeded, but there is nothing running to
    // report — IsStarted must end up false, not true over a dead job.
    private bool _jobEndedDuringStart;

    // Subset of the above: the loop ended because a slot *faulted* (the job could
    // not be constructed, a custom timing threw, ...). That is a failed start, so
    // Start() also reports false.
    private bool _faultedDuringStart;

    private readonly ILogger<JobScheduler>? _logger;

    // The user-requested concurrency limit (initially the configured one). The
    // reader pool is pinned at MaxConcurrency from the first Start() (not at
    // construction — see the queue options), and this value is the single source of
    // truth for how many slots are active, applied by pausing/resuming the controller
    // gates in RefreshConcurrency.
    private volatile int _limit;

    private readonly SaWorkChannel<IJobController> _queue;

    private readonly Func<int, IJobController> _createController;

    private readonly IJobRunner _runner;

    // Snapshot of settings.Properties.IsRunOnce (the schedule config that could
    // change it is applied before a scheduler is created).
    private readonly bool _isRunOnce;

    private IReadOnlyList<IJobController> _jobControllers = [];

    private static readonly TimeSpan DefaultShutdownTimeout = TimeSpan.FromSeconds(30);

    // How long Stop waits for running iterations to finish before giving up;
    // the same value bounds the queue's wait for readers on shutdown/force-cancel.
    private readonly TimeSpan _shutdownTimeout;


    public JobScheduler(
        IJobSettings settings,
        IJobRunner runner,
        Func<int, IJobController> createController,
        ILogger<JobScheduler>? logger = null)
    {

        _runner = runner;
        _createController = createController;
        _logger = logger;

        JobId = settings.JobId;

        // Config overlay is applied before a scheduler is ever created, so the
        // immutable snapshot below is final for the scheduler's lifetime.
        _isRunOnce = settings.Properties.IsRunOnce == true;

        _shutdownTimeout = settings.Properties.ShutdownTimeout ?? DefaultShutdownTimeout;

        // MaxConcurrency is the upper bound of the pre-allocated slot pool. It
        // defaults to the concurrency limit when only the latter is configured
        // (the documented contract — see IJobProperties.MaxConcurrency), and
        // both default to 1 when neither is set.
        int maxConcurrency = settings.Properties.MaxConcurrency
            ?? settings.Properties.ConcurrencyLimit.GetValueOrDefault(1);

        maxConcurrency = Math.Clamp(maxConcurrency, 1, int.MaxValue);

        _limit = Math.Clamp(settings.Properties.ConcurrencyLimit.GetValueOrDefault(1), 0, maxConcurrency);

        _queue = new SaWorkChannel<IJobController>(
            SaWorkQueueOptions.Create<IJobController>(RunJobAsync)
            .WithQueueCapacity(maxConcurrency)
            .WithMaxConcurrency(maxConcurrency)
            // The reader pool is raised to MaxConcurrency on the first Start() and
            // pinned there; the *effective* limit is applied by pausing/resuming the
            // slot gates (see RefreshConcurrency). The pool starts paused, so a
            // scheduler that is resolved but never started costs no reader tasks.
            // Letting the queue shrink to the limit instead hard-cancels a reader's
            // in-flight item — and an item here is a job's whole loop — so every slot
            // above the new limit would be gone for good: raising the limit again could
            // never bring it back without a full Stop+Start.
            .WithConcurrencyLimit(0)
            .WithSingleWriter(true)
            .WithShutdownTimeout(_shutdownTimeout)
            // An unexpected fault must not kill the queue (the default
            // ShutdownQueue is irreversible); a dead slot is dropped instead
            // and the next Start() restores the reader pool.
            .WithHandleItemFaulted((_, _) => SaExecutionErrorStrategy.StopReader)
        );
    }

    public Guid JobId { get; }

    public int ConcurrencyLimit
    {
        get => _limit;
        set
        {
            _limit = Math.Clamp(value, 0, _queue.MaxConcurrency);
            RefreshConcurrency();
        }
    }

    public bool IsStarted
    {
        get
        {
            lock (_lock)
            {
                return !_disposed && _started.GetValueOrDefault();
            }
        }
    }


    /// <summary>
    /// The number of tasks currently in the queue buffer
    /// (up to <see cref="Sa.Utils.WorkQueue.ISaWorkChannel{TInput}.MaxConcurrency"/>
    /// while the job is running, 0 otherwise).
    /// </summary>
    public int QueueTasks => _queue.QueueTasks;

    public IChangeToken StartChangeToken()
    {
        lock (_lock)
        {
            // The token signals "the running job stopped". When nothing is
            // running (or a start is still in flight) there is no pending
            // transition, so the returned token must not fire: an already-fired
            // token would claim a change that happened before the caller
            // subscribed. Poll IsStarted to observe a later start — this is a
            // change token, not a state query.
            if (_disposed || !_started.GetValueOrDefault()) return NoneChangeToken;

            return new CancellationChangeToken(_stoppingTokenSource.Token);
        }
    }


    public async Task<bool> StartAsync(CancellationToken cancellationToken)
    {
        CancellationToken stoppingToken;
        CancellationTokenSource source;

        CancellationTokenSource? previousSource;
        lock (_lock)
        {
            // A naturally completed RunOnce job stays stopped forever — its
            // Start() is refused, not silently re-run.
            if (_disposed || _runOnceCompleted || _started == null || _started == true)
            {
                return false;
            }

            _started = null;

            previousSource = _stoppingTokenSource;
            _stoppingTokenSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);

            source = _stoppingTokenSource;
            stoppingToken = source.Token;
        }

        // Arm the stop observation before anything can cancel the token (see the method: the state
        // must follow the caller's token even when no slot ever runs to observe it).
        RegisterStopObservation(source);

        // Cancel and dispose outside the lock: cancellation callbacks run on this
        // thread. (Stop() cancels under its lock on purpose — see the note there.)
        if (previousSource is not null)
        {
            CancelAndDispose(previousSource);
        }

        List<IJobController> controllers = new(capacity: _queue.MaxConcurrency);

        bool success = false;

        try
        {
            await SpawnSlotsAsync(controllers, stoppingToken, cancellationToken);
            success = true;
        }
        catch (OperationCanceledException)
        {
            // Shutdown requested during startup — or the previous run did not drain
            // within the shutdown timeout.
        }
        catch (ObjectDisposedException)
        {
            // The scheduler (or its queue) was disposed while starting
        }
        finally
        {
            success = CompleteStart(success, controllers);
        }

        RefreshConcurrency();

        return success;
    }

    /// <summary>
    /// Spawns the slot pool and enqueues one paused controller per slot. A throw (cancellation,
    /// disposal) unwinds to <see cref="StartAsync"/>'s catch blocks, which leave the start failed.
    /// </summary>
    private async Task SpawnSlotsAsync(
        List<IJobController> controllers,
        CancellationToken stoppingToken,
        CancellationToken cancellationToken)
    {
        // Re-spawn readers lost by a previous abort/force-cancel, and spawn the
        // whole pool on the first start (the queue is created paused).
        // Setting the same value is a no-op when the pool is healthy.
        _queue.ConcurrencyLimit = _queue.MaxConcurrency;

        // Bounded: a previous run's iteration may ignore cancellation (Stop only
        // waits out the shutdown timeout), and an unbounded wait here would hang
        // Restart()/Start() forever. A timeout fails this start instead.
        using var idleCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        idleCts.CancelAfter(_shutdownTimeout);

        await _queue.WaitForIdleAsync(cancellationToken: idleCts.Token);

        for (var i = 0; i < _queue.MaxConcurrency; i++)
        {
            IJobController controller = _createController(i);
            controller.Pause();
            controllers.Add(controller);
            await _queue.EnqueueAsync(controller, stoppingToken, stoppingToken);
        }
    }

    /// <summary>
    /// Finishes a start attempt: applies the stop/end/fault flags recorded while the slots were
    /// being spawned, publishes the controller list on success and shuts the created slots down
    /// on failure. Returns the effective result — the value <see cref="StartAsync"/> reports.
    /// </summary>
    private bool CompleteStart(bool success, List<IJobController> controllers)
    {
        lock (_lock)
        {
            // A Stop() that landed while the readers were being spawned wins:
            // consume the request here and treat the start as failed, so the
            // job does not run (the request Stop made was not a no-op).
            if (success && _stopRequested)
            {
                success = false;
            }

            // The job already ended (or faulted) while the slots were being
            // spawned. A fault is a failed start; a natural completion (immediate
            // RunOnce, unsatisfiable schedule) did start the job — it just must
            // not be reported as running.
            bool endedDuringStart = _jobEndedDuringStart;
            if (_faultedDuringStart)
            {
                success = false;
            }

            _stopRequested = false;
            _jobEndedDuringStart = false;
            _faultedDuringStart = false;

            _started = success && !endedDuringStart;

            // Keep the previous list on a failed start: those controllers (and their
            // DI scopes) still need to be reachable by Dispose. The controllers this
            // failed attempt created are shut down by the failure branch below.
            if (success)
            {
                _jobControllers = controllers;
            }
        }

        if (!success)
        {
            // Cancel the token this start created first, so any loop that
            // already began unwinds on its next await, then dispose the
            // already-created (possibly enqueued) controllers.
            List<Exception>? exceptions = null;
            try
            {
                TryCancel(_stoppingTokenSource);
            }
            catch (Exception ex)
            {
                (exceptions ??= []).Add(ex);
            }

            ShutdownControllers(controllers, ref exceptions);

            if (exceptions is { Count: > 0 })
            {
                throw new AggregateException("A failed job start could not fully tear down its controllers.", exceptions);
            }
        }

        return success;
    }

    private static void ShutdownControllers(
        IEnumerable<IJobController> controllers,
        ref List<Exception>? exceptions)
    {
        foreach (var controller in controllers)
        {
            try
            {
                controller.Shutdown();
            }
            catch (Exception ex)
            {
                (exceptions ??= []).Add(ex);
            }
        }
    }

    /// <summary>
    /// Cancels the source, ignoring one a concurrent Stop/Dispose already disposed: the state that
    /// cancellation would announce has been announced by that path.
    /// </summary>
    private static void TryCancel(CancellationTokenSource source)
    {
        try
        {
            source.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // ignore
        }
    }

    /// <summary>
    /// Cancels and disposes a superseded start's token source, outside the lock: cancellation
    /// callbacks (including the stop observation) run on this thread.
    /// </summary>
    private static void CancelAndDispose(CancellationTokenSource source)
    {
        TryCancel(source);
        source.Dispose();
    }

    /// <summary>
    /// Marks the job stopped as soon as its stop token fires, whatever the slots are doing.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The stop token is linked to the caller's token, so cancelling the caller's token (the host's
    /// startup token, a scoped request, ...) ends the job without <see cref="StopAsync"/> being called. The
    /// scheduler used to learn about that only from a slot, in <see cref="RunJobAsync"/> — and the queue
    /// drops an item whose producer token is already cancelled <i>before</i> invoking the processor
    /// (<c>SaWorkChannel.ExecuteItemAsync</c> throws at its cancellation gate and reports the item as
    /// <c>Aborted</c>), so a slot that never started left <see cref="IsStarted"/> true over a dead job
    /// forever. Subscribing here makes the transition independent of slot timing.
    /// </para>
    /// <para>
    /// Only the state is flipped: the readers are left to unwind on the cancellation they already
    /// observe. <see cref="AbortJob"/> would additionally force-cancel the reader pool, which is what
    /// <see cref="StopAsync"/> deliberately does <i>not</i> do — it drains for up to the shutdown timeout —
    /// and <see cref="StopAsync"/> cancels this very token, so the callback must not decide that.
    /// </para>
    /// </remarks>
    private void RegisterStopObservation(CancellationTokenSource source)
    {
        try
        {
            _ = source.Token.Register(
                static state =>
                {
                    var (scheduler, source) = ((JobScheduler Scheduler, CancellationTokenSource Source))state!;
                    scheduler.OnStopTokenCancelled(source);
                },
                (Scheduler: this, Source: source));
        }
        catch (ObjectDisposedException)
        {
            // The scheduler was disposed between the lock and here: the job is over either way.
        }
    }

    /// <summary>
    /// Reflects a fired stop token in the scheduler state, unless the token belongs to a superseded
    /// start (a new <see cref="StartAsync"/> cancels the previous source before arming its own) or the
    /// scheduler is already disposed.
    /// </summary>
    private void OnStopTokenCancelled(CancellationTokenSource source)
    {
        lock (_lock)
        {
            if (_disposed || !ReferenceEquals(_stoppingTokenSource, source)) return;

            // A Start() is still spawning slots: record the end instead of racing its completion,
            // which consumes the flag and reports the start as not started.
            if (_started is null)
            {
                _jobEndedDuringStart = true;
                return;
            }

            // Stop() sets this too, right after the Cancel() that lands here; both write the same
            // value, and the drain that follows Stop() is untouched.
            _started = false;
        }
    }

    private void RefreshConcurrency()
    {
        IReadOnlyList<IJobController> controllers;

        lock (_lock)
        {
            controllers = _jobControllers;
        }

        // The requested limit — not the queue's, which is pinned at MaxConcurrency
        // so the default reader pool is never torn down by a limit change.
        int limit = _limit;

        for (int i = 0; i < controllers.Count; i++)
        {
            if (i < limit)
            {
                controllers[i].Resume();
            }
            else
            {
                controllers[i].Pause();
            }
        }
    }
}
