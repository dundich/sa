# Scheduling and work queues

[← Samples Quick Start](README.md) · [Русский](Background-ru.md)

## 6. Schedule.Console

Demonstrates `Sa.Schedule` — a scheduled job executor with failure handling strategies.

### What it does

1. Prompts whether to run as a hosted service (Y/n).
2. Registers `SomeJob` that runs every 2 seconds and aborts itself on error.
3. Adds an interceptor that logs `<beg>` / `<end>` around each execution.
4. After 5s stops the scheduler, waits 2s, then restarts.
5. After 30s cancels everything.

### Run

```powershell
# Interactive: press 'n' for standalone mode or 'y' for hosted service
dotnet run --project Schedule.Console
```

### Standalone mode expected output

```
Hello, Schedule! As host service (Y/n): n

<beg>
2026-07-01T... 0: Some 2
<end>
<beg>
2026-07-01T... 1: Some 2
<end>
err 0
err 1
*** stopped & start after 2 sec
<beg>
2026-07-01T... 0: Some 2
<end>
*** cancelled on timeout
*** THE END ***
```

## 7. WorkQueue.Console

Demonstrates `Sa.Utils.WorkQueue` — a bounded, back-pressured task queue with runtime concurrency scaling.

### What it does

1. Creates a `SaWorkChannel<int>` with an initial concurrency limit of 3 and a max of 8.
2. Enqueues a batch of 10 items.
3. While items flow, scales concurrency up to 6 and back down to 2 on the fly.
4. Waits for idle, reports the processed count.
5. Gracefully shuts down — in-flight items finish, remaining items are reported as `Faulted`.

### Run

```powershell
dotnet run --project WorkQueue.Console
```

### Expected output

```
=== Sa.WorkQueue sample ===
Enqueued 10 items, concurrency = 3
[8] #1 started
[8] #1 -> Running
...
Scaled up -> concurrency = 6
Scaled down -> concurrency = 2
Processed 10 items, queue is idle: True
Enabled after shutdown: False
*** THE END ***
```

## 9. Schedule.Configuration.Console

Demonstrates `Sa.Schedule` where the jobs are declared in code and then re-timed or disabled from `appsettings.json` — configuration wins over code, no rebuild needed.

### What it does

1. Declares three jobs in code with defaults: `Heartbeat` every 30s, `SlowReport` every 2s, `NightlyCleanup` every 15min.
2. Calls `FromConfiguration("Schedule")`, so the `Schedule:Jobs` section overrides them:
   - `Heartbeat` → every 2s and fires at startup (`Immediate`);
   - `SlowReport` → `Disabled`;
   - `NightlyCleanup` → cron `0 3 * * *`.
3. Prints the bound options, then runs for 12 seconds so the override is visible.

### Run

```powershell
dotnet run --project Schedule.Configuration.Console
```

### Expected output

```
appsettings.json (Schedule:Jobs) — the code defaults above are overridden:
  Heartbeat        Immediate=True  Every=00:00:02
  SlowReport       Disabled=True
  NightlyCleanup   Cron=0 3 * * *
```
