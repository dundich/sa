# Define jobs and choose a schedule

[← Sa.Schedule](Readme.md) · [Русский](Jobs-ru.md)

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

Use `Run` for services and a cancellation token. Choose `RunWithContext` to access the iteration number, history or logger.

```csharp
services.AddSingleton(TimeProvider.System);
services.AddScoped<ICleanup, Cleanup>();
services.AddSaSchedule(b =>
{
    b.UseHostedService();

    b.AddJob()
        .Run<ICleanup>((cleanup, ct) => cleanup.DeleteExpiredAsync(ct))
        .WithScopeLifetime(JobScopeLifetime.PerIteration)
        .EveryMinutes(5);

    b.AddJob()
        .RunWithContext<ICleanup, TimeProvider>((ctx, cleanup, clock, ct) =>
            cleanup.ReportAsync(ctx.NumIterations, clock.GetUtcNow(), ct))
        .EveryHours(1);
});
```

- Call `Run` or `RunWithContext` once after `AddJob()` or `AddJob(jobId)`, then configure the schedule.
- Return a `Task`. The optional `IJobContext` comes first, followed by zero to four services in type argument order and finally the `CancellationToken`.
- Services come from the job scope. By default each concurrent slot reuses its scoped instances. Choose `PerIteration` for fresh instances on every iteration.
- Built-in DI checks registrations when building settings for enabled jobs. Instances are resolved during execution.

Without services, use `b.AddJob().Run(ct => PingAsync(ct))`. The shorthand `b.AddJob((ctx, ct) => PingAsync(ctx, ct))` still works for handlers with context.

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
