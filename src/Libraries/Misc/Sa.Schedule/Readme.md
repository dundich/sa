# Sa.Schedule

**English** | [Русский](Readme-ru.md)

A .NET task scheduler — periodic and one-shot jobs, dynamic concurrency control, error recovery strategies, interceptors, and graceful shutdown.

## Installation

```bash
dotnet add package Sa.Schedule
```

---

## Contents

- [Installation](#installation)
- [Features](#features)
- [Quick Start](#quick-start)
- [Multiple Schedules (Keyed)](#multiple-schedules-keyed)
  - [Rules](#rules)
- [Defining Jobs](#defining-jobs)
  - [Lambda Jobs](#lambda-jobs)
- [Job Configuration (Builder API)](#job-configuration-builder-api)
  - [Jobs without a timing](#jobs-without-a-timing)
- [Configuration via appsettings.json](#configuration-via-appsettingsjson)
  - [Per-job options](#per-job-options)
  - [Matching a job to its section](#matching-a-job-to-its-section)
  - [Precedence and validation](#precedence-and-validation)
- [Cron Scheduling](#cron-scheduling)
- [Concurrency Model](#concurrency-model)
- [Error Handling](#error-handling)
  - [Error Handling Actions](#error-handling-actions)
  - [Global Error Handler](#global-error-handler)
  - [Failures outside a run](#failures-outside-a-run)
  - [JobException](#jobexception)
- [Interceptors](#interceptors)
- [Runtime Management](#runtime-management)
  - [IScheduler](#ischeduler)
  - [IJobScheduler](#ijobscheduler)
- [Best Practices](#best-practices)
- [License](#license)

## Features

- **[Periodic & one-shot jobs](#defining-jobs)** — `EveryMinutes`, `EveryHours`, `RunOnce`, etc.
- **[Cron scheduling](#cron-scheduling)** — 5-field expressions, or 6 fields with a leading seconds field.
- **[Dynamic concurrency](#concurrency-model)** — change `ConcurrencyLimit` on the fly.
- **[Error recovery policies](#error-handling)** — suppress errors, stop individual job or the whole app.
- **[Interceptors](#interceptors)** — chain-of-responsibility for logging, metrics, tracing.
- **[Lambda jobs](#lambda-jobs)** — anonymous delegates without dedicated classes.
- **[Graceful shutdown](#runtime-management)** — configurable timeout for running iterations.
- **[Scoped services](#defining-jobs)** — one DI scope per slot run or per iteration.
- **[Multiple independent schedules](#multiple-schedules-keyed)** — several keyed schedules in one container, each with its own jobs, options, interceptors and handlers.

---

## Quick Start

```csharp
var builder = Host.CreateEmptyApplicationBuilder(args);

builder.Services.AddSaSchedule(b =>
{
    b.UseHostedService()
     .AddJob<CleanupJob>((sp, job) =>
     {
         job.EveryMinutes(5)
            .WithName("Database cleanup")
            .WithConcurrencyLimit(2)
            .ConfigureErrorHandling(err => err
                .ThenAbortJob());
     })
     .AddJob<ReportGenerationJob>(jobId: Guid.Parse("7c9e6679-7425-40de-944b-e07fc1f90ae7"))
        .EveryHours(1)
        .StartImmediate();
});

var app = builder.Build();
await app.RunAsync();
```

---

## Multiple Schedules (Keyed)

`AddSaSchedule` can be called with a schedule name to register a **fully independent** schedule under that DI key — its own jobs, own interceptors, own global error handlers and its own `ScheduleOptions` (bound from its own configuration section, applied to its own named options instance). Resolve it as a keyed service:

```csharp
services.AddSaSchedule("reports", b =>
{
    b.UseHostedService()
     .AddJob<ReportGenerationJob>()
        .EveryHours(1);
});

services.AddSaSchedule("cleanup", b =>
{
    b.UseHostedService()
     .AddJob<CleanupJob>((sp, job) => job.EveryMinutes(5));
});

var reports = sp.GetRequiredKeyedService<IScheduler>("reports");
var cleanup = sp.GetRequiredKeyedService<IScheduler>("cleanup");
```

Each schedule is a self-contained nest: `IScheduler`, `IScheduleSettings`, `IJobFactory`, `IJobErrorHandler` and the named `ScheduleOptions` are all registered keyed by the schedule name, and every job, interceptor and error handler lands in that schedule's own slot. A job in one schedule never sees another schedule's settings, and starting/stopping one scheduler leaves the other untouched.

Everything else — `TimeProvider`, `IJobRunner`, `IServiceScopeFactory` — stays shared and unkeyed.

### Rules

- **Repeated calls with the same name accumulate.** Like the keyless overload, several `AddSaSchedule("name", ...)` calls fold their jobs/interceptors/handlers into the same schedule — that is how libraries that contribute jobs compose into one named schedule. A second *configuring* call (one whose builder calls `FromConfiguration(...)` or `Options(...)`) for the same name throws, per name: the guard is tracked per schedule, not globally.
- **The keyless overload registers the default schedule.** It is resolved unkeyed (`GetRequiredService<IScheduler>()`) and is also registered as a keyed alias under `Setup.DefaultName` (`"default"`), so both resolution styles work for it. `AddSaSchedule(Setup.DefaultName, ...)` is exactly the keyless call — it does **not** create a second, separately keyed schedule.
- **Some libraries use a named schedule, not the default one.** `AddDeliveryJob`, `AddPartCleaning` and `AddPartMigration` register into whichever schedule the calling module is scoped to. `Sa.Outbox` scopes its delivery jobs to its own named schedule (`OutboxScope.DefaultKey`, `"outbox"`) so they never collide with the application's default one; the partitional modules register into the default schedule when used directly and into the caller's named schedule when a keyed module is used.
- **Job ids.** An explicit `jobId` must be unique per schedule across job types — two different job types sharing one id throw an `ArgumentException` (at `AddSaSchedule` time) that names both types. Registering the *same* type with the same id is the documented accumulation case and merges into one job. Omit `jobId` to get a unique generated id per registration.
- **`IValidateOptions<ScheduleOptions>` runs for every named options instance**, so per-schedule validation fires the same way the default schedule's does.

```csharp
// Named options per schedule, each bound from its own section
services.AddSaSchedule("a", b =>
{
    b.AddJob<JobA>().WithName("JA").EveryMinutes(1);
    b.FromConfiguration("ScheduleA");       // binds ScheduleOptions("a")
    b.Options(o => o.Configure(...));        // same pipeline as the keyless overload
});
```

---

## Defining Jobs

Jobs implement the `IJob` interface:

```csharp
public class CleanupJob : IJob
{
    private readonly ILogger<CleanupJob> _logger;
    private readonly IDbConnection _db;

    public CleanupJob(ILogger<CleanupJob> logger, IDbConnection db)
    {
        _logger = logger;
        _db = db;
    }

    public async Task ExecuteAsync(IJobContext context, CancellationToken cancellationToken)
    {
        _logger.LogInformation("Running cleanup — iteration #{Num}", context.NumIterations);
        await _db.ExecuteAsync("DELETE FROM temp_table WHERE created_at < @now",
            new { now = DateTimeOffset.UtcNow }, cancellationToken);
    }
}
```

`PerRun` (default) opens one DI scope per slot on first execution and retains it across pauses. Use `PerIteration` for a fresh job, scoped interceptors and scoped dependencies such as DbContext on each execution. The runner awaits disposal after error handling, before the next delay or iteration. Singletons stay shared. Counters and history belong to the slot. A shutdown timeout leaves a running job in charge of its scope until it exits.

```csharp
services.AddSaSchedule(b => b.AddJob<ReportJob>()
    .WithScopeLifetime(JobScopeLifetime.PerIteration)
    .WithHistoryCapacity(10)
    .EveryMinutes(5));
```

See the [allocation measurements](../../../Benchmarks/Sa.Schedule.Benchmarks/Readme.md).

### Lambda Jobs

For quick one-off tasks without a dedicated class:

```csharp
b.AddJob((context, ct) =>
{
    Console.WriteLine($"Hello at {context.ExecuteAt}");
    return Task.CompletedTask;
}, jobId: Guid.NewGuid())
 .EverySeconds(10);
```

---

## Job Configuration (Builder API)

| Method | Description |
|---|---|
| `.WithName(string)` | Human-readable job name |
| `.StartImmediate()` | Execute on first start without waiting for the interval |
| `.RunOnce()` | Execute exactly once, then stop permanently |
| `.WithInitialDelay(TimeSpan)` | Delay before the first execution |
| `.EveryTime(TimeSpan, string?)` | Periodic interval with optional timing name |
| `.EverySeconds(int)` | Convenience alias for seconds |
| `.EveryMinutes(int)` | Convenience alias for minutes |
| `.EveryHours(int)` | Convenience alias for hours |
| `.EveryDays(int)` | Convenience alias for days |
| `.OnceIn(TimeSpan)` | Run once after a delay |
| `.WithCron(string, string?)` | Schedule using cron expression (minute hour dayOfMonth month dayOfWeek) |
| `.WithTimeZone(TimeZoneInfo)` / `.WithTimeZone(string id)` | Time zone the cron expression is read in — "0 9 * * *" means 09:00 where you live. IANA (`Europe/Moscow`) or Windows (`Russian Standard Time`) ids; duration timings are unaffected. Unset = UTC |
| `.WithScopeLifetime(JobScopeLifetime)` | DI scope per slot run (default) or per iteration |
| `.WithHistoryCapacity(int)` | Keep N previous contexts on a stack for debugging |
| `.WithTag(object)` | Attach arbitrary metadata |
| `.WithConcurrencyLimit(int)` | Number of concurrent executions |
| `.WithMaxConcurrency(int)` | Maximum slots allocated |
| `.WithShutdownTimeout(TimeSpan)` | How long `StopAsync` waits for running iterations to finish (default 30s) |
| `.Disable()` | Register but don't start |
| `.Merge(IJobProperties)` | Merge another configuration |
| `.ConfigureErrorHandling(Action<IJobErrorHandlingBuilder>)` | Error recovery policy |

### Jobs without a timing

Registering a job without any timing (`Every*`/`WithCron`) is not an error — the job runs **back-to-back**: as soon as one iteration finishes, the next one starts, with no wait in between. This mode is meant for frequent operations that pace themselves with their own wait inside `IJob.ExecuteAsync` (draining a queue, polling a channel). If the job has nothing to block on, it will spin and burn CPU — give it a timing, or make the internal wait block.

---

## Configuration via appsettings.json

Jobs are usually configured in code (builder API above), but you can also drive them from a configuration file. `AddSaSchedule` binds an optional section — recorded with `b.FromConfiguration("Schedule")` inside the same `configure` delegate — to `ScheduleOptions` on the standard `Microsoft.Extensions.Options` pipeline, and its values are applied **on top of** the code-registered jobs — configuration wins, in both directions (including `Disabled: false` re-enabling a job that was `Disable()` in code).

```csharp
services.AddSaSchedule(
    configure: b =>
    {
        b.UseHostedService();
        b.AddJob<Heartbeat>().WithName("Heartbeat").EverySeconds(30);
        b.AddJob<SlowReport>().WithName("SlowReport").EverySeconds(2);
        b.AddJob<NightlyCleanup>().WithName("NightlyCleanup").EveryMinutes(15);
        b.FromConfiguration("Schedule");
    });
```

```json
{
  "Schedule": {
    "Jobs": {
      "Heartbeat":      { "Every": "00:00:02" },
      "SlowReport":     { "Disabled": true },
      "NightlyCleanup": { "Cron": "0 3 * * *" }
    }
  }
}
```

`Heartbeat` now runs every 2 seconds (was 30), `SlowReport` is silent (was every 2 s), `NightlyCleanup` runs on cron at 03:00 (was every 15 min).

The same `configure` delegate also owns the settings pipeline — `.Options(...)` hands you the
standard `OptionsBuilder<ScheduleOptions>`, so there is one configuration channel for everything:

```csharp
services.AddSaSchedule(
    configure: b =>
    {
        b.AddJob<Heartbeat>().WithName("Heartbeat").EverySeconds(30);
        b.FromConfiguration("Schedule");
        b.Options(o => o                             // escape hatch — beats config
            .Configure(x => x.TimeZone = "UTC")
            .Validate(x => x.Jobs.Count <= 32, "At most 32 configured jobs."));
    });
```

### Per-job options

| Property | Type | Effect |
|---|---|---|
| `ScopeLifetime` | `JobScopeLifetime?` | `PerRun` / `PerIteration` |
| `HistoryCapacity` | `int?` | Non-negative snapshot limit per slot. Zero disables history |
| `Disabled` | `bool?` | `true` stops the job; `false` re-enables a job disabled in code |
| `Immediate` | `bool?` | `true` runs the job on the first tick, without waiting for its timing; `false` reverts a code `StartImmediate()` |
| `IsRunOnce` | `bool?` | `true` runs the job exactly once and never again; `false` restores the periodic schedule of a code `RunOnce()` |
| `Cron` | `string?` | cron expression — 5 fields, or 6 with seconds first — replaces any timing set in code |
| `Every` | `TimeSpan?` | interval — replaces any timing set in code |
| `TimeZone` | `string?` | time zone the job's `Cron` is read in (IANA or Windows id), overriding the code zone or a schedule-wide `ScheduleOptions.TimeZone` |
| `InitialDelay` | `TimeSpan?` | delay before the first run |
| `ConcurrencyLimit` | `int?` | slots actively running at any moment; not negative; the scheduler clamps it down to `MaxConcurrency` |
| `MaxConcurrency` | `int?` | absolute number of pre-allocated slots; at least 1 |

All are optional; a property absent from the config leaves the code value untouched. `Cron` and `Every` are mutually exclusive — setting both is a validation error, as are a negative `ConcurrencyLimit`, a `MaxConcurrency` below 1 and a cron expression that can never fire (for example `0 0 31 4 *`; see [strict calendar validation](./Cron/CRON.md#strict-calendar-validation)). `TimeSpan` uses the constant form `[d.]hh:mm:ss`: `00:05:00` is five **minutes**, `00:00:30` is thirty **seconds**.

### Matching a job to its section

A job is matched to a `Jobs:<key>` entry by its name (`WithName(...)`), falling back to `typeof(Job).FullName` when no name was set. **Renaming a job in code silently detaches it from its section.** Entries whose key matches no registered job — and unknown property names within a job — are ignored.

### Precedence and validation

Within one job the order is code registration → section binding → your `Options(...)` callback (`b.Options(o => ...)` on the same builder), so a `Configure` call there has the last word over the file. `ValidateOnStart()` turns an invalid value into an `OptionsValidationException` at host start, and the same check runs the first time the options are read — so a misconfiguration fails fast rather than deep in a job run.

A full working example lives in [`Samples/Schedule.Configuration.Console`](../../../Samples/Schedule.Configuration.Console).

---

## Cron Scheduling

5-field expression: `minute hour day-of-month month day-of-week`; add a leading seconds field for second precision (`second minute hour day-of-month month day-of-week`). Supports `*`, `,`, `-`, `/`.

- [Detailed Cron documentation (EN)](./Cron/CRON.md) · [(RU)](./Cron/CRON-ru.md)

```csharp
b.AddJob<DailyReport>().WithCron("0 9 * * *");       // Every day at 9:00 AM
b.AddJob<HealthCheck>().WithCron("*/15 * * * *");    // Every 15 minutes
b.AddJob<WeekdayCleanup>().WithCron("30 14 * * 1-5"); // Weekdays at 2:30 PM
```

By default the expression is evaluated against the scheduler's clock (**UTC**). Use `WithTimeZone` to read it on a local wall clock — the expression then means "9:00 where you live", and a DST transition shifts the moment by the transition delta instead of drifting an hour:

```csharp
b.AddJob<DailyReport>().WithCron("0 9 * * *").WithTimeZone("Europe/Moscow");
```

The same effect is available from config via `ScheduleOptions.TimeZone` (all jobs) or a job's `TimeZone` option. The zone applies to cron timings only — `Every*` intervals are durations and are unaffected.

---

## Concurrency Model

- **`ConcurrencyLimit`** — how many slots run the job concurrently. Each slot runs its **own loop**, so a timing-based job with a limit of 3 executes three times per occurrence (a daily cron job with limit 3 fires three times at that time). Can be changed at runtime via `IJobScheduler.ConcurrencyLimit`.
- **`MaxConcurrency`** — total number of slots pre-allocated. `ConcurrencyLimit ≤ MaxConcurrency`.
- **Defaults** — when `MaxConcurrency` is not set it equals the effective `ConcurrencyLimit` (so `WithConcurrencyLimit(5)` alone allocates 5 slots); when neither is set, both default to **1**. An unset `ConcurrencyLimit` defaults to 1 even when `MaxConcurrency` is larger (slots are pre-allocated but only one is active).
- **Dynamic adjustment pauses/resumes the pre-allocated slots** — it never recreates them. A slot that is running when the limit drops finishes its current iteration, then waits; raising the limit again resumes it. `ConcurrencyLimit = 0` pauses the whole job while leaving `IsStarted` true.
- `AllocatedSlots` counts all outstanding slots, including paused and draining slots. `ActiveSlots` counts slots enabled by the current limit, including slots awaiting a scheduled occurrence. A paused slot can still be finishing an iteration.

---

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

---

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

---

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

---

## Best Practices

1. **Always use `UseHostedService()`** — integrates with Generic Host lifecycle
2. **Prefer typed jobs over lambdas** — better testability and DI resolution
3. **Set `ConcurrencyLimit` appropriately** — avoid overwhelming downstream systems
4. **Use `DoSuppressError` for transient failures** — don't crash on recoverable errors
5. **Add interceptors for cross-cutting concerns** — logging, metrics, distributed tracing
6. **Monitor via `IJobScheduler.IsStarted` and `ActiveSlots`** — integrate with health checks
7. **Use `OnceIn(TimeSpan)` for migration jobs** — run once after deployment delay
8. **Disable jobs instead of removing** — useful for feature flags and gradual rollout

---

## License

MIT
