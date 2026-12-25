using Microsoft.Extensions.DependencyInjection;
using Sa.Schedule;
using Sa.Schedule.Engine;
using Sa.Schedule.Settings;

namespace Sa.ScheduleTests;

/// <summary>
/// Unit tests for the real <see cref="JobController"/> — pause/resume gate,
/// timing-based gating, abort-on-exhaustion, and DI-scope
/// lifecycle. No mocking framework: the DI container is the genuine
/// <see cref="ServiceProvider"/> (see <see cref="TrackingScopeFactory"/>) so
/// keyed-service lookups behave exactly as in production, while scope disposal
/// is tracked — the resource that would leak on a bug.
/// </summary>
public sealed class JobControllerLifecycleTests
{
    [Fact]
    public async Task Execute_Success_Completes_WithoutError()
    {
        var jobId = Guid.NewGuid();
        var settings = JobSettings.Create<RecordingJob>(jobId);
        var controller = MakeController(settings);

        controller.Start();
        await controller.ExecuteAsync(TestContext.Current.CancellationToken);
        controller.ExecutionCompleted();

        // A successful completion must not mark the controller aborted.
        Assert.False(controller.AbortedByError);

        controller.Shutdown();
    }

    [Fact]
    public async Task Execute_Error_HandlerThrows_SetsAbortFlag()
    {
        // When the resolved IJobErrorHandler throws, the controller marks itself
        // aborted — mirroring the "action was applied" contract.
        var jobId = Guid.NewGuid();
        var settings = JobSettings.Create<FailingJob>(jobId);

        var controller = MakeController(settings, services =>
            services.AddScoped<IJobErrorHandler>(_ =>
                throw new InvalidOperationException("handler failed")));
        controller.Start();

        controller.ExecutionFailed(new InvalidOperationException("boom"));

        Assert.True(controller.AbortedByError);

        controller.Shutdown();
    }

    [Fact]
    public void ExecutionFailed_BeforeAnyExecution_StillAppliesTheErrorPolicy()
    {
        // A throwing custom timing fails in CanExecute — after Start() but before the first
        // execution opens the run's scope. The configured handler must still be resolved
        // (in a short-lived scope of its own) and its decision honoured.
        var jobId = Guid.NewGuid();
        var settings = JobSettings.Create<FailingJob>(jobId);

        int handlerCalls = 0;

        var factory = TrackingScopeFactory.Create(services =>
        {
            services.AddKeyedScoped<RecordingJob>(jobId);
            services.AddScoped<IJobErrorHandler>(_ =>
                new ConsumingErrorHandler(() => handlerCalls++));
        });

        var controller = new JobController(0, settings, new InterceptorSettings([]), factory, TimeProvider.System);

        controller.Start();
        controller.ExecutionFailed(new InvalidOperationException("timing failed"));

        Assert.Equal(1, handlerCalls);
        Assert.False(controller.AbortedByError);

        controller.Shutdown();
    }

    [Fact]
    public async Task Execute_NoHandler_DoesNotSetAbortFlag()
    {
        // With no IJobErrorHandler registered, the error path resolves
        // a null handler and returns normally — the abort flag stays false.
        var jobId = Guid.NewGuid();
        var settings = JobSettings.Create<FailingJob>(jobId);

        var controller = MakeController(settings);
        controller.Start();

        controller.ExecutionFailed(new InvalidOperationException("boom"));

        Assert.False(controller.AbortedByError);

        controller.Shutdown();
    }

    [Fact]
    public async Task Execute_SuppressedError_DoesNotAbort()
    {
        var jobId = Guid.NewGuid();
        var settings = JobSettings.Create<FailingJob>(jobId);
        settings.ErrorHandling.DoSuppressError(_ => true); // suppress everything

        var controller = MakeController(settings);
        controller.Start();

        controller.ExecutionFailed(new InvalidOperationException("boom"));

        // Suppressed errors never mark the controller aborted.
        Assert.False(controller.AbortedByError);

        controller.Shutdown();
    }

    [Fact]
    public async Task CanExecute_Immediate_TrueOnFirstRun()
    {
        var jobId = Guid.NewGuid();
        var settings = JobSettings.Create<RecordingJob>(jobId);
        settings.Properties.StartImmediate();

        var controller = MakeController(settings);

        var result = await controller.CanExecuteAsync(TestContext.Current.CancellationToken);

        Assert.Equal(CanJobExecuteResult.Ok, result);

        controller.Shutdown();
    }

    [Fact]
    public async Task CanExecute_Timing_DelayThenOk()
    {
        var jobId = Guid.NewGuid();
        var settings = JobSettings.Create<RecordingJob>(jobId);
        settings.Properties.WithTiming(JobTiming.EveryTime(TimeSpan.FromMilliseconds(30)));

        var controller = MakeController(settings);

        var result = await controller.CanExecuteAsync(TestContext.Current.CancellationToken);

        Assert.Equal(CanJobExecuteResult.Ok, result);

        controller.Shutdown();
    }

    [Fact]
    public async Task CanExecute_Timing_NoNextOccurrence_Aborts()
    {
        // Feb 30 can never occur -> the timing yields no next occurrence ->
        // the loop must abort instead of spinning forever.
        var jobId = Guid.NewGuid();
        var settings = JobSettings.Create<RecordingJob>(jobId);
        settings.Properties.WithCron("0 0 30 2 *");

        var controller = MakeController(settings);

        var result = await controller.CanExecuteAsync(TestContext.Current.CancellationToken);

        Assert.Equal(CanJobExecuteResult.Abort, result);

        controller.Shutdown();
    }

    [Fact]
    public async Task CanExecute_RunOnce_AfterFirstIteration_Aborts()
    {
        var jobId = Guid.NewGuid();
        var settings = JobSettings.Create<RecordingJob>(jobId);
        settings.Properties.RunOnce();

        var controller = MakeController(settings);
        controller.Start();

        // First iteration is allowed.
        Assert.Equal(CanJobExecuteResult.Ok,
            await controller.CanExecuteAsync(TestContext.Current.CancellationToken));

        await controller.ExecuteAsync(TestContext.Current.CancellationToken);

        // Second iteration must abort: RunOnce has fired.
        Assert.Equal(CanJobExecuteResult.Abort,
            await controller.CanExecuteAsync(TestContext.Current.CancellationToken));

        controller.Shutdown();
    }

    [Fact]
    public async Task FirstExecute_CreatesScope_Shutdown_DisposesScope_NoLeak()
    {
        var jobId = Guid.NewGuid();
        var settings = JobSettings.Create<RecordingJob>(jobId);

        var factory = TrackingScopeFactory.Create(services =>
            services.AddKeyedScoped<RecordingJob>(jobId));

        var controller = new JobController(0, settings, new InterceptorSettings([]), factory, TimeProvider.System);

        controller.Start();
        await controller.ExecuteAsync(TestContext.Current.CancellationToken);
        controller.Shutdown();

        var scopes = factory.Scopes;
        Assert.Single(scopes);
        Assert.True(scopes[0].Disposed);
    }

    [Fact]
    public void Start_WithoutExecution_OpensNoScope()
    {
        // A slot that is started for a job firing hours from now must not pin its scoped
        // services (a DbContext, a connection) for the whole wait: the scope is opened on
        // the first execution and reused from then on.
        var jobId = Guid.NewGuid();
        var settings = JobSettings.Create<RecordingJob>(jobId);
        settings.Properties.WithCron("0 3 * * *");

        var factory = TrackingScopeFactory.Create(services =>
            services.AddKeyedScoped<RecordingJob>(jobId));

        var controller = new JobController(0, settings, new InterceptorSettings([]), factory, TimeProvider.System);

        controller.Start();

        Assert.Empty(factory.Scopes);

        controller.Shutdown();
    }

    [Fact]
    public async Task Shutdown_WithoutStart_NoScopeCreated_NoLeak()
    {
        var jobId = Guid.NewGuid();
        var settings = JobSettings.Create<RecordingJob>(jobId);

        var factory = TrackingScopeFactory.Create(services =>
            services.AddKeyedScoped<RecordingJob>(jobId));

        // Never started -> no scope was ever created.
        var controller = new JobController(0, settings, new InterceptorSettings([]), factory, TimeProvider.System);
        controller.Shutdown();

        Assert.Empty(factory.Scopes);
    }

    [Fact]
    public void PauseResume_AreIdempotent_AfterStart()
    {
        var jobId = Guid.NewGuid();
        var settings = JobSettings.Create<RecordingJob>(jobId);
        var controller = MakeController(settings);
        controller.Start();

        controller.Pause();
        controller.Pause(); // no-op
        controller.Resume();
        controller.Resume(); // no-op

        controller.Shutdown();
        Assert.True(true);
    }

    [Fact]
    public async Task CanExecute_DelayBeyondTaskDelayCeiling_DoesNotFault_IsCancellable()
    {
        // Regression (#1): Task.Delay rejects a single delay above int.MaxValue ms
        // (~24.9 days) with ArgumentOutOfRangeException. The wait must be chunked
        // instead — otherwise the exception escapes CanExecuteAsync (outside the runner's
        // per-iteration try/catch), faults the queue item and silently kills the slot
        // while IsStarted still reports true.
        var jobId = Guid.NewGuid();
        var settings = JobSettings.Create<RecordingJob>(jobId);
        settings.Properties.EveryTime(TimeSpan.FromDays(60));

        var controller = MakeController(settings);
        using var cts = new CancellationTokenSource();

        Task<CanJobExecuteResult> run = controller.CanExecuteAsync(cts.Token).AsTask();

        // Give a (synchronously) faulting implementation a chance to surface.
        await Task.Delay(50, TestContext.Current.CancellationToken);

        Assert.False(run.IsFaulted, run.Exception?.ToString());
        Assert.False(run.IsCompleted);

        // The chunked wait must still honour cancellation.
        await cts.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);

        controller.Shutdown();
    }

    [Fact]
    public async Task WaitToRun_InitialDelayBeyondTaskDelayCeiling_DoesNotFault_IsCancellable()
    {
        // Same regression for the second Task.Delay call site: a long InitialDelay
        // (e.g. OnceIn/WithInitialDelay of 60 days) must not fault WaitToRun —
        // a fault there skips controller.Start() and the slot dies silently.
        var jobId = Guid.NewGuid();
        var settings = JobSettings.Create<RecordingJob>(jobId);
        settings.Properties.WithInitialDelay(TimeSpan.FromDays(60));

        var controller = MakeController(settings);
        using var cts = new CancellationTokenSource();

        Task run = controller.WaitToRunAsync(cts.Token).AsTask();

        await Task.Delay(50, TestContext.Current.CancellationToken);

        Assert.False(run.IsFaulted, run.Exception?.ToString());
        Assert.False(run.IsCompleted);

        await cts.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);

        controller.Shutdown();
    }

    [Fact]
    public void Execute_ErrorHandlerCannotBeResolved_AbortsWithoutThrowing()
    {
        // A handler whose factory throws means the policy cannot be applied at all.
        // The job must still abort (same contract as a throwing handler), and the
        // failure must not escape ExecutionFailed — it is logged instead.
        var jobId = Guid.NewGuid();
        var settings = JobSettings.Create<FailingJob>(jobId);

        var controller = MakeController(settings, services =>
            services.AddScoped<IJobErrorHandler>(_ =>
                throw new InvalidOperationException("handler factory failed")));

        controller.Start();

        controller.ExecutionFailed(new InvalidOperationException("boom"));

        Assert.True(controller.AbortedByError);

        controller.Shutdown();
    }

    [Fact]
    public void Execute_ErrorHandlerReceivesTheOriginalException_NotTheWrapper()
    {
        // The handler is documented to receive the exception the job actually threw
        // (the same object retry/suppress see); the JobException wrapper, with its
        // ContextSnapshot, stays available as IJobContext.LastError.
        var jobId = Guid.NewGuid();
        var settings = JobSettings.Create<FailingJob>(jobId);

        Exception? seen = null;
        IJobContext? seenContext = null;

        var controller = MakeController(settings, services =>
            services.AddScoped<IJobErrorHandler>(_ =>
                new RecordingErrorHandler((context, exception) =>
                {
                    seenContext = context;
                    seen = exception;
                })));

        controller.Start();

        var original = new InvalidOperationException("boom");
        controller.ExecutionFailed(original);

        controller.Shutdown();

        Assert.Same(original, seen);
        Assert.IsType<JobException>(TestValue.Required(seenContext).LastError);
    }

    [Fact]
    public async Task Runner_CanExecuteThrows_ReportsToPolicyAndEndsTheRun()
    {
        // A throwing custom timing used to escape RunLoop, fault the queue item and
        // kill the slot while IsStarted still reported true. It must go through the
        // job error policy and end the run (which the scheduler turns into teardown).
        var jobId = Guid.NewGuid();
        var settings = JobSettings.Create<RecordingJob>(jobId);
        settings.Properties.WithTiming(new ThrowingTiming());

        var controller = MakeController(settings);
        controller.Start();

        JobRunResult result = await new JobRunner()
            .RunAsync(controller, TestContext.Current.CancellationToken);

        // A loop-level failure is reported as "faulted", not "finished": the scheduler
        // tears the slot down but must not consume a RunOnce budget for it.
        Assert.Equal(JobRunResult.Faulted, result);

        controller.Shutdown();
    }

    [Fact]
    public void Execute_FailedSnapshot_IncludesTheFailureBeingReported()
    {
        // The snapshot used to be taken before FailedIterations was incremented, so
        // ContextSnapshot.FailedIterations lagged the context by one.
        var jobId = Guid.NewGuid();
        var settings = JobSettings.Create<FailingJob>(jobId);

        IJobContext? seenContext = null;

        var controller = MakeController(settings, services =>
            services.AddScoped<IJobErrorHandler>(_ =>
                new RecordingErrorHandler((context, _) => seenContext = context)));

        controller.Start();

        controller.ExecutionFailed(new InvalidOperationException("boom"));

        controller.Shutdown();

        Assert.NotNull(seenContext);
        Assert.Equal(1UL, seenContext.FailedIterations);
        Assert.Equal(1UL, TestValue.Required(seenContext.LastError).ContextSnapshot.FailedIterations);
    }

    [Fact]
    public async Task Runner_ImmediateFirstIteration_PushesContextSnapshot()
    {
        // The Immediate early-return skipped PushStackSnapshot, so an immediate job's
        // first (and, when RunOnce, only) iteration saw an empty context stack.
        var jobId = Guid.NewGuid();
        var settings = JobSettings.Create<StackProbeJob>(jobId);
        settings.Properties.RunOnce().StartImmediate().WithHistoryCapacity(5);

        int? observedDepth = null;

        var factory = TrackingScopeFactory.Create(services =>
            services.AddKeyedScoped<StackProbeJob>(jobId, (_, _) =>
                new StackProbeJob(depth => observedDepth = depth)));

        var controller = new JobController(
            0, settings, new InterceptorSettings([]), factory, TimeProvider.System);

        JobRunResult result = await new JobRunner()
            .RunAsync(controller, TestContext.Current.CancellationToken);

        Assert.Equal(JobRunResult.Finished, result);
        Assert.Equal(1, observedDepth);
    }

    private static JobController MakeController(
        JobSettings settings,
        Action<IServiceCollection>? extra = null)
    {
        var jobId = settings.JobId;
        var jobType = settings.JobType;
        var factory = TrackingScopeFactory.Create(services =>
        {
            services.AddKeyedScoped(jobType, jobId);
            extra?.Invoke(services);
        });

        return new JobController(0, settings, new InterceptorSettings([]), factory, TimeProvider.System);
    }

    sealed class RecordingJob : IJob
    {
        public Task ExecuteAsync(IJobContext context, CancellationToken cancellationToken)
            => Task.CompletedTask;
    }

    sealed class FailingJob : IJob
    {
        public Task ExecuteAsync(IJobContext context, CancellationToken cancellationToken)
            => throw new InvalidOperationException("always fails");
    }

    /// <summary>
    /// Stands in for the schedule's <c>IJobErrorHandler</c>: returns normally, i.e.
    /// "the error was consumed and the job continues".
    /// </summary>
    sealed class ConsumingErrorHandler(Action onHandle) : IJobErrorHandler
    {
        public void HandleError(IJobContext context, Exception exception) => onHandle();
    }

    /// <summary>
    /// Captures what the error path actually passes to the handler.
    /// </summary>
    sealed class RecordingErrorHandler(Action<IJobContext, Exception> onHandle) : IJobErrorHandler
    {
        public void HandleError(IJobContext context, Exception exception) => onHandle(context, exception);
    }

    /// <summary>Fails the way a broken custom timing would.</summary>
    sealed class ThrowingTiming : IJobTiming
    {
        public string TimingName => "throwing";

        public DateTimeOffset? GetNextOccurrence(DateTimeOffset dateTime)
            => throw new InvalidOperationException("timing failed");
    }

    /// <summary>Reports the context-stack depth it was handed on execution.</summary>
    sealed class StackProbeJob(Action<int> onExecute) : IJob
    {
        public Task ExecuteAsync(IJobContext context, CancellationToken cancellationToken)
        {
            onExecute(context.Stack.Count());
            return Task.CompletedTask;
        }
    }
}
