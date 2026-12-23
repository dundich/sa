# Create partitions and set retention

[← Configuration](Readme.md) · [Русский](Maintenance-ru.md)

`ForwardDays` controls how far ahead partitions are prepared. `DropPartsAfterRetention` controls how long old data stays available. Allow time for outages, retries and replay before shortening retention.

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
| `UseTestSettings()` | `AsBackgroundJob = false`, `ForwardDays = 0` (no forward movement), `ExecutionInterval = 0` |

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

Controls the partition-dropping job: daily partitions older than the retention window are dropped from every outbox table.

| Property | Type | Default | Description |
|---|---|---|---|
| `AsBackgroundJob` | `bool` | `true` | `true` — the cleanup job runs on schedule. `false` — the job is `Disable()`; `IPartitionCleanupService` stays resolvable for manual runs |
| `DropPartsAfterRetention` | `TimeSpan` | `30 days` | Retention window: each run drops partitions whose partition timestamp is older than `now − DropPartsAfterRetention`. E.g. with the default, yesterday's partitions are dropped once they are more than 30 days old |
| `ExecutionInterval` | `TimeSpan` | `4 h` | Repeat interval of the cleanup job (the property default is a fixed 4 hours, no jitter — jitter is added only by `UseProductionSettings()`) |

### Fluent methods (`PgOutboxCleanupSettingsExtensions`)

| Method | Effect |
|---|---|
| `RunAsJob()` | `AsBackgroundJob = true` |
| `RunImmediately()` | `AsBackgroundJob = false` |
| `SetAsJob(bool asJob)` | Sets `AsBackgroundJob` explicitly |
| `WithRetentionPeriod(TimeSpan retentionPeriod)` | Sets `DropPartsAfterRetention`; throws `ArgumentException` if `<= TimeSpan.Zero` |
| `WithRetentionDays(int days)` | `DropPartsAfterRetention = TimeSpan.FromDays(days)`; throws `ArgumentException` if `days <= 0` |
| `KeepForever()` | `DropPartsAfterRetention = TimeSpan.MaxValue` — never drop parts |
| `UseAggressiveCleanup()` | `AsBackgroundJob = true`, retention `7 days`, interval `1 h` |
| `UseConservativeCleanup()` | `AsBackgroundJob = true`, retention `90 days`, interval `1 day` |
| `UseProductionSettings()` | `AsBackgroundJob = true`, retention `30 days`, interval `4 h + 1–58 min jitter` |
| `UseTestSettings()` | `AsBackgroundJob = false`, retention `TimeSpan.MaxValue` (never drop), `ExecutionInterval = 0` |

There is no `WithExecutionInterval` for cleanup — set the property directly if you need a custom interval.

### Example

```csharp
settings.CleanupSettings
    .RunAsJob()
    .WithRetentionDays(14);
settings.CleanupSettings.ExecutionInterval = TimeSpan.FromHours(2);
```
