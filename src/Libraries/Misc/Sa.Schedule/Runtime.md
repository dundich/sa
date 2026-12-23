# Pause, resume and monitor jobs

[← Sa.Schedule](Readme.md) · [Русский](Runtime-ru.md)

## Runtime Management

Access the scheduler via DI:

```csharp
public class Controller
{
    private readonly IScheduler _scheduler;

    public Controller(IScheduler scheduler)
        => _scheduler = scheduler;

    public async Task RestartAll(CancellationToken cancellationToken)
    {
        var count = await _scheduler.RestartAsync(cancellationToken);
        Console.WriteLine($"Restarted {count} jobs");
    }

    public async Task StopAll()
        => await _scheduler.StopAsync();

    public void ChangeConcurrency(Guid jobId, int newLimit)
    {
        var schedule = _scheduler.GetJob(jobId);
        schedule?.ConcurrencyLimit = newLimit;
    }
}
```

**Migration from 0.21**. The first token in `StartAsync` and `RestartAsync` now controls startup only. Replace `StartAsync(ct)` with `StartAsync(lifetimeToken: ct)` to retain the old behavior. Use `StartAsync(startupToken, lifetimeToken)` for independent deadlines. Cancelling startup leaves already started jobs running. A pre-cancelled restart leaves existing jobs untouched. Cancelling `StopAsync(ct)` ends the wait while shutdown continues within the job timeout.

Rename `GetSchedule` to `GetJob`, `StartChangeToken` to `GetStoppedToken`, `QueueTasks` to `AllocatedSlots`, `Disabled()` to `Disable()`, and `WithContextStackSize` / `ContextStackSize` to `WithHistoryCapacity` / `HistoryCapacity`.

### IScheduler

| Member | Description |
|---|---|
| `Settings` | Schedule-wide settings |
| `Jobs` | Collection of `IJobScheduler` |
| `StartAsync(startupToken, lifetimeToken)` | Start all non-disabled jobs |
| `RestartAsync(startupToken, lifetimeToken)` | Stop + restart the running jobs; returns the number actually restarted (stopped jobs are not revived; a job that fails to restart is logged and skipped) |
| `StopAsync(ct)` | Graceful stop; waits for running iterations up to each job's shutdown timeout (default 30s) |
| `GetJob(id)` | Find a specific job scheduler |

### IJobScheduler

| Member | Description |
|---|---|
| `JobId` | Unique identifier |
| `IsStarted` | Whether the job is currently running |
| `ActiveSlots` | Slots enabled by the limit |
| `AllocatedSlots` | Outstanding slots including paused slots |
| `ConcurrencyLimit` | Get/set active concurrency |
| `GetStoppedToken()` | Fires when the running job stops; never fires while the job is already stopped (no pending transition — poll `IsStarted` for a later start) |
| `StartAsync(startupToken, lifetimeToken)` | Start this job |
| `StopAsync(ct)` | Stop with timeout |

## Best Practices

1. **Always use `UseHostedService()`** — integrates with Generic Host lifecycle
2. **Prefer typed jobs over lambdas** — better testability and DI resolution
3. **Set `ConcurrencyLimit` appropriately** — avoid overwhelming downstream systems
4. **Use `DoSuppressError` for transient failures** — don't crash on recoverable errors
5. **Add interceptors for cross-cutting concerns** — logging, metrics, distributed tracing
6. **Monitor via `IJobScheduler.IsStarted` and `ActiveSlots`** — integrate with health checks
7. **Use `OnceIn(TimeSpan)` for migration jobs** — run once after deployment delay
8. **Disable jobs instead of removing** — useful for feature flags and gradual rollout

## Features

- **[Periodic & one-shot jobs](Jobs.md#defining-jobs)** — `EveryMinutes`, `EveryHours`, `RunOnce`, etc.
- **[Cron scheduling](Jobs.md#cron-scheduling)** — 5-field expressions, or 6 fields with a leading seconds field.
- **[Dynamic concurrency](Failures.md#concurrency-model)** — change `ConcurrencyLimit` on the fly.
- **[Error recovery policies](Failures.md#error-handling)** — suppress errors, stop individual job or the whole app.
- **[Interceptors](Failures.md#interceptors)** — chain-of-responsibility for logging, metrics, tracing.
- **[Lambda jobs](Jobs.md#lambda-jobs)** — anonymous delegates without dedicated classes.
- **[Graceful shutdown](#runtime-management)** — configurable timeout for running iterations.
- **[Scoped services](Jobs.md#defining-jobs)** — one DI scope per slot run or per iteration.
- **[Multiple independent schedules](Registration.md#multiple-schedules-keyed)** — several keyed schedules in one container, each with its own jobs, options, interceptors and handlers.
