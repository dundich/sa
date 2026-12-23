# Configure multiple schedules and appsettings

[← Sa.Schedule](Readme.md) · [Русский](Registration-ru.md)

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
