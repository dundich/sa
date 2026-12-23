using Microsoft.Extensions.Logging;

namespace Sa.Schedule.Engine;

internal sealed class Scheduler(
    IScheduleSettings settings,
    IJobFactory factory,
    ILogger<Scheduler>? logger = null)
    : IScheduler, IDisposable, IAsyncDisposable
{
    private int _disposeState;

    public IScheduleSettings Settings => settings;

    public IReadOnlyCollection<IJobScheduler> Jobs { get; } = [.. settings
        .GetJobSettings()
        .Select(factory.CreateJobSchedule)];

    /// <summary>
    /// Start all jobs
    /// </summary>
    public async Task<int> StartAsync(CancellationToken startupToken = default, CancellationToken lifetimeToken = default)
    {
        startupToken.ThrowIfCancellationRequested();
        lifetimeToken.ThrowIfCancellationRequested();
        var results = await Task.WhenAll(
            Jobs
                .Select(c => c.StartAsync(startupToken, lifetimeToken)));
        return results.Count(r => r);
    }

    public async Task<int> RestartAsync(CancellationToken startupToken = default, CancellationToken lifetimeToken = default)
    {
        startupToken.ThrowIfCancellationRequested();
        lifetimeToken.ThrowIfCancellationRequested();
        // Restart only what is running (a stopped job — error-aborted, run-once
        // consumed — is not brought back), and count the jobs that actually started
        // again rather than the ones that were merely stopped.
        IJobScheduler[] jobs = [.. Jobs.Where(c => c.IsStarted)];

        // Either token can interrupt the wait for the previous run. Only the original
        // lifetime token may remain attached to the new run.
        using var linked = startupToken.CanBeCanceled && lifetimeToken.CanBeCanceled
            ? CancellationTokenSource.CreateLinkedTokenSource(startupToken, lifetimeToken)
            : null;
        var restartToken = linked?.Token ?? (startupToken.CanBeCanceled ? startupToken : lifetimeToken);
        try
        {
            int[] results = await Task.WhenAll(jobs.Select(c => RestartJobAsync(c, restartToken, lifetimeToken)));
            return results.Count(r => r == 1);
        }
        catch (OperationCanceledException) when (linked is not null)
        {
            startupToken.ThrowIfCancellationRequested();
            lifetimeToken.ThrowIfCancellationRequested();
            throw;
        }
    }

    private async Task<int> RestartJobAsync(IJobScheduler job, CancellationToken startupToken, CancellationToken lifetimeToken)
    {
        try
        {
            await job.StopAsync(startupToken);
            return await job.StartAsync(startupToken, lifetimeToken) ? 1 : 0;
        }
        catch (OperationCanceledException) when (startupToken.IsCancellationRequested || lifetimeToken.IsCancellationRequested)
        {
            // The caller cancelled the restart — do not disguise it as a broken job.
            throw;
        }
        catch (Exception ex)
        {
            // One job's teardown must not prevent the others from being restarted.
            if (logger is not null)
            {
                SchedulerLog.LogJobRestartFailed(logger, job.JobId, ex);
            }

            return 0;
        }
    }

    public async Task StopAsync(CancellationToken cancellationToken = default)
    {
        await Task.WhenAll(Jobs.Select(c => c.StopAsync(cancellationToken)));
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposeState, 1) == 0)
        {
            List<Exception>? exceptions = null;

            foreach (var job in Jobs)
            {
                try
                {
                    job.Dispose();
                }
                catch (Exception ex)
                {
                    (exceptions ??= []).Add(ex);
                }
            }

            ThrowIfAny(exceptions);
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposeState, 1) != 0) return;

        List<Exception>? exceptions = null;

        try
        {
            await StopAsync();
        }
        catch (Exception ex)
        {
            (exceptions ??= []).Add(ex);
        }

        // A throwing stop or one job's teardown must not leave the remaining jobs
        // (and their controllers/scopes) undisposed.
        foreach (var job in Jobs)
        {
            try
            {
                await job.DisposeAsync();
            }
            catch (Exception ex)
            {
                (exceptions ??= []).Add(ex);
            }
        }

        ThrowIfAny(exceptions);
    }

    private static void ThrowIfAny(List<Exception>? exceptions)
    {
        if (exceptions is { Count: > 0 })
        {
            throw new AggregateException("One or more scheduled jobs failed to dispose.", exceptions);
        }
    }
}
