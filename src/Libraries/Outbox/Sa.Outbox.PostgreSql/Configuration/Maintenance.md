# Create partitions and set retention

[FromConfiguration · WithPartitions · WithMetrics · IOutboxCursorManager](../Operations.md)

[← Configuration](Readme.md) · [Русский](Maintenance-ru.md)

Use [per-table retention](../Retention.md) for new registrations. Legacy retention settings below apply only without `WithPartitions` and `FromConfiguration`.

## PgOutboxMigrationSettings

Controls the partition-creation job (daily partitions are created for the time-sorted columns).

| Property | Type | Default | Description |
|---|---|---|---|
| `AsBackgroundJob` | `bool` | `true` | `true` — the migration job is scheduled: it starts immediately on host startup and then repeats every `ExecutionInterval`. `false` — the job is registered but `Disable()`; the `IPartitionMigrationService` is still resolvable so you can run a migration manually (e.g. `WaitMigrationAsync(...)`) |
| `ForwardDays` | `int` | `2` | How far ahead the migration moves: each run ensures partitions exist for today .. today + `ForwardDays − 1` (i.e. `ForwardDays = 2` → today and tomorrow). This is what keeps the partitioning "ahead of the clock" without manual DDL |
| `ExecutionInterval` | `TimeSpan` | `6 h` + random 1–58 min | Repeat interval of the migration job. The default is not a fixed 6 hours: `6 h + Random.Shared.Next(1, 59) minutes` (roll happens when the settings object is constructed). The jitter de-synchronizes several replicas/instances so they don't all try to migrate in the same instant |

### Fluent methods (`PgOutboxMigrationSettingsExtensions`)

| Method | Effect |
|---|---|
| `RunAsJob()` | `AsBackgroundJob = true` |
| `WithExecutionInterval(TimeSpan interval)` | Sets `ExecutionInterval`; throws `ArgumentException` if `interval <= TimeSpan.Zero` |
| `UseProductionSettings()` | `AsBackgroundJob = true`, `ForwardDays = 7`, `ExecutionInterval = 6 h + 1–58 min jitter` |
| `UseDevelopmentSettings()` | `AsBackgroundJob = true`, `ForwardDays = 1`, `ExecutionInterval = 1 h` |
| `UseTestSettings()` | `AsBackgroundJob = false`, 1 h |

### Example

```csharp
settings.MigrationSettings.UseProductionSettings();
// or precisely:
settings.MigrationSettings
    .RunAsJob()
    .WithExecutionInterval(TimeSpan.FromHours(6));
settings.MigrationSettings.ForwardDays = 3;
```

## PgOutboxCleanupSettings

Configures scheduling and budgets. Tables without an explicit policy are kept indefinitely.

| Property | Type | Default | Description |
|---|---|---|---|
| `AsBackgroundJob` | `bool` | `true` | `true` — the cleanup job runs on schedule. `false` — the job is `Disable()`; `IPartitionCleanupService` stays resolvable for manual runs |
| `ExecutionInterval` | `TimeSpan` | `4 h` | Repeat interval of the cleanup job (the property default is a fixed 4 hours, no jitter — jitter is added only by `UseProductionSettings()`) |

### Fluent methods (`PgOutboxCleanupSettingsExtensions`)

| Method | Effect |
|---|---|
| `RunAsJob()` | `AsBackgroundJob = true` |
| `RunImmediately()` | `AsBackgroundJob = false` |
| `SetAsJob(bool asJob)` | Sets `AsBackgroundJob` explicitly |
| `UseProductionSettings()` | `AsBackgroundJob = true`, 4 h + jitter |
| `UseTestSettings()` | `AsBackgroundJob = false`, 1 h |

There is no `WithExecutionInterval` for cleanup — set the property directly if you need a custom interval.

### Example

```csharp
settings.CleanupSettings
    .RunAsJob();
settings.Partitions.Message.DropAfter(TimeSpan.FromDays(14)).RequireCompletedDeliveries();
settings.CleanupSettings.ExecutionInterval = TimeSpan.FromHours(2);
```
