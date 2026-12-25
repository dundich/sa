using Microsoft.Extensions.DependencyInjection;
using Sa.Schedule;

namespace Sa.ScheduleTests;

/// <summary>
/// Regression test for the error-abort lifecycle: when the job fails and
/// <c>ThenAbortJob</c> is configured, the job must stop, but the underlying
/// work queue must stay alive, so the job can be restarted via Stop() + Start().
/// (Before the fix the error handler's throw reached the work queue and
/// permanently shut it down, so the restart failed.)
/// </summary>
public sealed class JobAbortIntegrationTests : IAsyncDisposable
{
    private static CancellationToken TestToken => TestContext.Current.CancellationToken;
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    private sealed class Attempt
    {
        private int _calls;

        public int Calls => Volatile.Read(ref _calls);
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Fail { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Enter()
        {
            Interlocked.Increment(ref _calls);
            Entered.TrySetResult();
        }
    }

    private sealed class FailingJob(Attempt attempt) : IJob
    {
        public async Task ExecuteAsync(IJobContext context, CancellationToken cancellationToken)
        {
            attempt.Enter();
            await attempt.Fail.Task.WaitAsync(cancellationToken);
            throw new InvalidOperationException("always fails");
        }
    }

    private Attempt _attempt = new();
    private readonly ServiceProvider _provider;
    private readonly IScheduler _scheduler;
    private readonly IJobScheduler _jobScheduler;

    public JobAbortIntegrationTests()
    {
        var services = new ServiceCollection();

        var jobId = Guid.NewGuid();

        services.AddTransient(_ => _attempt);
        services.AddSaSchedule(b =>
        {
            b.AddJob<FailingJob>((sp, job) =>
            {
                job
                    .EveryTime(TimeSpan.FromMilliseconds(10))
                    .StartImmediate()
                    .WithConcurrencyLimit(1)
                    .WithMaxConcurrency(2)
                    .ConfigureErrorHandling(err => err.ThenAbortJob());
            }, jobId);
        });

        _provider = services.BuildServiceProvider();
        _scheduler = _provider.GetRequiredService<IScheduler>();
        _jobScheduler = TestValue.Required(_scheduler.GetJob(jobId));
    }

    [Fact]
    public async Task AbortStopsJob_QueueStaysAlive_JobIsRestartable()
    {
        await VerifyAbortAsync();

        // A second execution proves the abort left the underlying queue usable.
        _attempt = new Attempt();
        await VerifyAbortAsync();
    }

    private async Task VerifyAbortAsync()
    {
        Assert.Equal(1, await _scheduler.StartAsync(TestToken));
        await _attempt.Entered.Task.WaitAsync(Timeout, TestToken);

        // StartAsync reports a successful start even if an immediate job has
        // already aborted. Hold the failure until the stop observer is armed.
        Assert.True(_jobScheduler.IsStarted);
        var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var registration = _jobScheduler.GetStoppedToken().RegisterChangeCallback(_ => stopped.TrySetResult(), null);
        _attempt.Fail.SetResult();

        await stopped.Task.WaitAsync(Timeout, TestToken);
        Assert.False(_jobScheduler.IsStarted);
        await _scheduler.StopAsync(TestToken);
        Assert.Equal(1, _attempt.Calls);
    }

    public async ValueTask DisposeAsync()
        => await _provider.DisposeAsync();
}
