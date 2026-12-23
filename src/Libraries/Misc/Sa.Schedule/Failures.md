# Limit concurrency and handle failures

[← Sa.Schedule](Readme.md) · [Русский](Failures-ru.md)

## Concurrency Model

- **`ConcurrencyLimit`** — how many slots run the job concurrently. Each slot runs its **own loop**, so a timing-based job with a limit of 3 executes three times per occurrence (a daily cron job with limit 3 fires three times at that time). Can be changed at runtime via `IJobScheduler.ConcurrencyLimit`.
- **`MaxConcurrency`** — total number of slots pre-allocated. `ConcurrencyLimit ≤ MaxConcurrency`.
- **Defaults** — when `MaxConcurrency` is not set it equals the effective `ConcurrencyLimit` (so `WithConcurrencyLimit(5)` alone allocates 5 slots); when neither is set, both default to **1**. An unset `ConcurrencyLimit` defaults to 1 even when `MaxConcurrency` is larger (slots are pre-allocated but only one is active).
- **Dynamic adjustment pauses/resumes the pre-allocated slots** — it never recreates them. A slot that is running when the limit drops finishes its current iteration, then waits; raising the limit again resumes it. `ConcurrencyLimit = 0` pauses the whole job while leaving `IsStarted` true.
- `AllocatedSlots` counts all outstanding slots, including paused and draining slots. `ActiveSlots` counts slots enabled by the current limit, including slots awaiting a scheduled occurrence. A paused slot can still be finishing an iteration.

## Error Handling

> **Migration note (0.22 → next):** the job-level retry policy was removed. `IfErrorRetry`, `IJobErrorHandling.RetryCount` / `HasRetryAttempts`, `IJobContext.FailedRetries` and `IJobSnapshot.FailedRetries` no longer exist, and the previous implicit default of 2 retries is gone. A non-suppressed failure now goes straight to the global error handler and the per-job action on the first failure — with the default `CloseApplication` that stops the application immediately. If a job needs retries, implement them inside the job (or with an interceptor) rather than in the error policy.

Each job defines its own error policy:

```csharp
.ConfigureErrorHandling(err => err
    .DoSuppressError(ex => ex is TimeoutException)  // Suppress timeouts silently
    .ThenAbortJob())                  // Stop this job only
```

### Error Handling Actions

| Action | Behavior |
|---|---|
| `CloseApplication` | Stop the entire application via `IHostApplicationLifetime.StopApplication()` (**default**) |
| `AbortJob` | Stop only the current job; other jobs continue |
| `StopAllJobs` | Stop all jobs **of the same schedule** — a keyed schedule stops only its own jobs |

### Global Error Handler

Register a global handler that runs before the per-job action is chosen:

```csharp
b.AddErrorHandler((context, exception) =>
{
    // Return true to consume (suppress) the error
    // Return false to let per-job handling decide
    if (exception is InvalidOperationException)
    {
        context.Logger.LogWarning("Known issue: {Msg}", exception.Message);
        return true;
    }
    return false;
});
```

`exception` is the exception the job actually threw — the same object the suppress
predicate sees. The wrapped `JobException` (with its `ContextSnapshot`) is available as
`context.LastError`.

Handlers accumulate: registering more than one — including from separate `AddSaSchedule` calls —
means the error is consumed as soon as **any** handler returns `true`. Only when every handler
returns `false` does the per-job error policy decide. Errors suppressed by
`DoSuppressError` never reach a handler.

### Failures outside a run

A failure that does not come from `IJob.ExecuteAsync` stops the whole job (all of its slots)
instead of only one slot:

- a job or interceptor that cannot be constructed is logged, and the job is stopped;
- a throwing custom `IJobTiming` (or any other loop-level failure) is reported to the job's
  error policy once and then the job is stopped — the loop is not restarted, because the
  loop's state is no longer known.

Neither counts as a **natural completion**, so a `RunOnce` job keeps its single run and can
be started again once the cause is fixed.

### JobException

When a job throws, it's wrapped in `JobException` containing:
- `JobContext` — full context at failure time
- `ContextSnapshot` — lightweight snapshot (scalar properties + stack depth), avoids expensive deep clone
- `InnerException` — the original exception

## Interceptors

Interceptors wrap every job execution, implementing chain-of-responsibility:

```csharp
public class LoggingInterceptor : IJobInterceptor
{
    private readonly ILogger<LoggingInterceptor> _logger;

    public LoggingInterceptor(ILogger<LoggingInterceptor> logger)
        => _logger = logger;

    public async Task OnHandleAsync(IJobContext context, Func<Task> next, object? key, CancellationToken ct)
    {
        _logger.LogInformation("[{Job}] Starting", context.JobName);
        var sw = Stopwatch.StartNew();
        try
        {
            await next();
            sw.Stop();
            _logger.LogInformation("[{Job}] Completed in {Ms}ms", context.JobName, sw.ElapsedMilliseconds);
        }
        catch (Exception ex)
        {
            sw.Stop();
            _logger.LogError(ex, "[{Job}] Failed after {Ms}ms", context.JobName, sw.ElapsedMilliseconds);
            throw;
        }
    }
}

// Register globally
b.AddInterceptor<LoggingInterceptor>();
```

Multiple interceptors can be registered — the first registered is the outermost wrapper, the last registered the innermost (closest to the job): `OnHandle` runs in registration order.
