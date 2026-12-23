# Создание партиций и сроки хранения

[← Конфигурация](Readme-ru.md) · [English](Maintenance.md)

`ForwardDays` задаёт запас партиций на будущее. `DropPartsAfterRetention` определяет срок хранения старых данных. При выборе срока учтите возможные простои, повторы и время на ручное восстановление.

## PgOutboxMigrationSettings

Управляет job-ом создания партиций (дневные партиции создаются для timestamp-колонок, отсортированных по времени).

| Свойство | Тип | По умолчанию | Описание |
|---|---|---|---|
| `AsBackgroundJob` | `bool` | `true` | `true` — job миграции расписан: стартует сразу при запуске host'а, затем повторяется каждые `ExecutionInterval`. `false` — job зарегистрирован, но `Disable()`; `IPartitionMigrationService` по-прежнему резолвится, так что миграцию можно запустить вручную (например, `WaitMigrationAsync(...)`) |
| `ForwardDays` | `int` | `2` | Насколько вперёд двигается миграция: за один прогон гарантируется существование партиций на сегодня .. сегодня + `ForwardDays − 1` (т.е. `ForwardDays = 2` → сегодня и завтра). Это и «подтягивает» партиционирование вперёд по времени без ручного DDL |
| `ExecutionInterval` | `TimeSpan` | `6 ч` + случайные 1–58 мин | Интервал повтора job-а миграции. Значение по умолчанию — не фиксированные 6 часов: `6 ч + Random.Shared.Next(1, 59) минут` (рандом генерируется при создании объекта настроек). Jitter рассинхронизирует несколько реплик/инстансов, чтобы они не пытались мигрировать в один и тот же момент |

### Fluent-методы (`PgOutboxMigrationSettingsExtensions`)

| Метод | Эффект |
|---|---|
| `RunAsJob()` | `AsBackgroundJob = true` |
| `WithExecutionInterval(TimeSpan interval)` | Устанавливает `ExecutionInterval`; бросает `ArgumentException`, если `interval <= TimeSpan.Zero` |
| `UseProductionSettings()` | `AsBackgroundJob = true`, `ForwardDays = 7`, `ExecutionInterval = 6 ч + jitter 1–58 мин` |
| `UseDevelopmentSettings()` | `AsBackgroundJob = true`, `ForwardDays = 1`, `ExecutionInterval = 1 ч` |
| `UseTestSettings()` | `AsBackgroundJob = false`, `ForwardDays = 0` (без движения вперёд), `ExecutionInterval = 0` |

### Пример

```csharp
settings.MigrationSettings.UseProductionSettings();
// либо явно:
settings.MigrationSettings
    .RunAsJob()
    .WithExecutionInterval(TimeSpan.FromHours(6));
settings.MigrationSettings.ForwardDays = 3;
```

## PgOutboxCleanupSettings

Управляет job-ом дропа партиций: дневные партиции старше окна retention дропаются из всех таблиц outbox.

| Свойство | Тип | По умолчанию | Описание |
|---|---|---|---|
| `AsBackgroundJob` | `bool` | `true` | `true` — cleanup job работает по расписанию. `false` — job `Disable()`; `IPartitionCleanupService` по-прежнему резолвится для ручного запуска |
| `DropPartsAfterRetention` | `TimeSpan` | `30 дней` | Окно retention: за один прогон дропаются партиции, чей timestamp-партиционирования старше `now − DropPartsAfterRetention`. Например, с дефолтом вчерашние партиции дропаются, когда им исполнится более 30 дней |
| `ExecutionInterval` | `TimeSpan` | `4 ч` | Интервал повтора cleanup job (свойство по умолчанию — ровно 4 часа, без jitter; jitter добавляет только `UseProductionSettings()`) |

### Fluent-методы (`PgOutboxCleanupSettingsExtensions`)

| Метод | Эффект |
|---|---|
| `RunAsJob()` | `AsBackgroundJob = true` |
| `RunImmediately()` | `AsBackgroundJob = false` |
| `SetAsJob(bool asJob)` | Явно устанавливает `AsBackgroundJob` |
| `WithRetentionPeriod(TimeSpan retentionPeriod)` | Устанавливает `DropPartsAfterRetention`; бросает `ArgumentException`, если `<= TimeSpan.Zero` |
| `WithRetentionDays(int days)` | `DropPartsAfterRetention = TimeSpan.FromDays(days)`; бросает `ArgumentException`, если `days <= 0` |
| `KeepForever()` | `DropPartsAfterRetention = TimeSpan.MaxValue` — партиции никогда не дропаются |
| `UseAggressiveCleanup()` | `AsBackgroundJob = true`, retention `7 дней`, interval `1 ч` |
| `UseConservativeCleanup()` | `AsBackgroundJob = true`, retention `90 дней`, interval `1 день` |
| `UseProductionSettings()` | `AsBackgroundJob = true`, retention `30 дней`, interval `4 ч + jitter 1–58 мин` |
| `UseTestSettings()` | `AsBackgroundJob = false`, retention `TimeSpan.MaxValue` (никогда не дропать), `ExecutionInterval = 0` |

Для cleanup нет `WithExecutionInterval` — для кастомного интервала задавайте свойство напрямую.

### Пример

```csharp
settings.CleanupSettings
    .RunAsJob()
    .WithRetentionDays(14);
settings.CleanupSettings.ExecutionInterval = TimeSpan.FromHours(2);
```
