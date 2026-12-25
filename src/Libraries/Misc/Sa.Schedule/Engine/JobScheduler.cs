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

    // Published only after the previous run drains. A late slot must never abort its successor.
    private CancellationTokenSource? _slotSource;
    private bool _stopping;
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

    private List<IJobController> _jobControllers = [];

    private static readonly TimeSpan DefaultShutdownTimeout = TimeSpan.FromSeconds(30);

    // How long Stop waits for running iterations to finish before giving up;
    // the same value bounds the queue's wait for readers on disposal.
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


    public int ActiveSlots => IsStarted ? Math.Min(_limit, AllocatedSlots) : 0;

    public int AllocatedSlots => _queue.QueueTasks;

    public IChangeToken GetStoppedToken()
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


    public async Task<bool> StartAsync(CancellationToken startupToken = default, CancellationToken lifetimeToken = default)
    {
        startupToken.ThrowIfCancellationRequested();
        lifetimeToken.ThrowIfCancellationRequested();
        CancellationToken stoppingToken;
        CancellationTokenSource source;

        CancellationTokenSource previousSource;
        lock (_lock)
        {
            // A naturally completed RunOnce job stays stopped forever — its
            // Start() is refused, not silently re-run.
            if (_disposed || _stopping || _cancellation is { IsCompleted: false } || _runOnceCompleted || _started != false)
            {
                return false;
            }

            _started = null;
            _cancellation = null;

            previousSource = _stoppingTokenSource;
            _stoppingTokenSource = lifetimeToken.CanBeCanceled
                ? CancellationTokenSource.CreateLinkedTokenSource(lifetimeToken)
                : new CancellationTokenSource();

            source = _stoppingTokenSource;
            stoppingToken = source.Token;
        }

        // Arm the stop observation before anything can cancel the token (see the method: the state
        // must follow the caller's token even when no slot ever runs to observe it).
        RegisterStopObservation(source);

        List<IJobController> controllers = new(capacity: _queue.MaxConcurrency);

        bool success = false;

        try
        {
            CancelAndDispose(previousSource);
            success = await SpawnSlotsAsync(controllers, startupToken, stoppingToken);
        }
        catch (OperationCanceledException) when (startupToken.IsCancellationRequested || stoppingToken.IsCancellationRequested)
        {
            // Internal stop during startup.
        }
        catch (ObjectDisposedException) when (_disposed)
        {
            // The scheduler (or its queue) was disposed while starting
        }
        finally
        {
            success = CompleteStart(success && !startupToken.IsCancellationRequested, controllers, source);
        }

        if (!success)
        {
            startupToken.ThrowIfCancellationRequested();
            lifetimeToken.ThrowIfCancellationRequested();
        }
        RefreshConcurrency();

        return success;
    }

    /// <summary>
    /// Spawns the slot pool and enqueues one paused controller per slot. A throw (cancellation,
    /// disposal) unwinds to <see cref="StartAsync"/>'s catch blocks, which leave the start failed.
    /// </summary>
    private async Task<bool> SpawnSlotsAsync(
        List<IJobController> controllers,
        CancellationToken startupToken,
        CancellationToken stoppingToken)
    {
        // Restore any lost readers and spawn the
        // whole pool on the first start (the queue is created paused).
        // Setting the same value is a no-op when the pool is healthy.
        _queue.ConcurrencyLimit = _queue.MaxConcurrency;

        // Bounded: a previous run's iteration may ignore cancellation (Stop only
        // waits out the shutdown timeout), and an unbounded wait here would hang
        // Restart()/Start() forever. A timeout fails this start instead.
        using var admission = startupToken.CanBeCanceled
            ? CancellationTokenSource.CreateLinkedTokenSource(startupToken, stoppingToken)
            : null;
        var admissionToken = admission?.Token ?? stoppingToken;
        using var idleCts = CancellationTokenSource.CreateLinkedTokenSource(admissionToken);
        idleCts.CancelAfter(_shutdownTimeout);
        try
        {
            await _queue.WaitForIdleAsync(cancellationToken: idleCts.Token);
        }
        catch (OperationCanceledException) when (!admissionToken.IsCancellationRequested && idleCts.IsCancellationRequested)
        {
            return false;
        }

        lock (_lock)
        {
            if (_disposed || _stopRequested || _runOnceCompleted) return false;
            _slotSource = _stoppingTokenSource;
        }

        for (var i = 0; i < _queue.MaxConcurrency; i++)
        {
            IJobController controller = _createController(i);
            controllers.Add(controller);
            controller.Pause();
            await _queue.EnqueueAsync(controller, admissionToken, stoppingToken);
        }
        return true;
    }

    /// <summary>
    /// Finishes a start attempt: applies the stop/end/fault flags recorded while the slots were
    /// being spawned, publishes the controller list on success and shuts the created slots down
    /// on failure. Returns the effective result — the value <see cref="StartAsync"/> reports.
    /// </summary>
    private bool CompleteStart(bool success, List<IJobController> controllers, CancellationTokenSource source)
    {
        bool endedDuringStart;
        lock (_lock)
        {
            // A Stop() that landed while the readers were being spawned wins:
            // consume the request here and treat the start as failed, so the
            // job does not run (the request Stop made was not a no-op).
            if (success && (_disposed || _stopRequested || source.IsCancellationRequested))
            {
                success = false;
            }

            // The job already ended (or faulted) while the slots were being
            // spawned. A fault is a failed start; a natural completion (immediate
            // RunOnce, unsatisfiable schedule) did start the job — it just must
            // not be reported as running.
            endedDuringStart = _jobEndedDuringStart;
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

        if (success && endedDuringStart) TryCancel(source);
        if (!success)
        {
            // Cancel the token this start created first, so any loop that
            // already began unwinds on its next await, then dispose the
            // already-created (possibly enqueued) controllers.
            List<Exception>? exceptions = null;
            try
            {
                TryCancel(source);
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
    /// Each reader observes the same execution token and unwinds on its own.
    /// </para>
    /// </remarks>
    private void RegisterStopObservation(CancellationTokenSource source)
    {
        try
        {
            _ = source.Token.UnsafeRegister(
                static state =>
                {
                    var (scheduler, source) = ((JobScheduler Scheduler, CancellationTokenSource Source))(state ?? throw new InvalidOperationException("Missing callback state."));
                    scheduler.OnStopTokenCancelled(source);
                },
                (Scheduler: this, Source: source));
        }
        catch (ObjectDisposedException) when (_disposed)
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

            _started = false;
        }
    }

    private void RefreshConcurrency()
    {
        // A concurrent setter must not leave the slots with a mixture of two limits.
        lock (_lock)
        {
            if (_disposed || _started != true) return;
            int limit = _limit;
            for (int i = 0; i < _jobControllers.Count; i++)
            {
                if (i < limit)
                {
                    _jobControllers[i].Resume();
                }
                else
                {
                    _jobControllers[i].Pause();
                }
            }
        }
    }
}
