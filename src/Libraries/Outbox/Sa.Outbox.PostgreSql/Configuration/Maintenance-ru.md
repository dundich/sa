# Создание партиций и сроки хранения

[FromConfiguration · WithPartitions · WithMetrics · IOutboxCursorManager](../Operations.md)

[← Конфигурация](Readme-ru.md) · [English](Maintenance.md)

Для новых регистраций задайте [сроки хранения по таблицам](../Retention-ru.md). Параметры старого API ниже относятся к регистрации без `WithPartitions` и `FromConfiguration`.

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
| `UseTestSettings()` | `AsBackgroundJob = false`, 1 h |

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

Настраивает расписание и лимиты. Без явной политики таблицы данные хранятся бессрочно.

| Свойство | Тип | По умолчанию | Описание |
|---|---|---|---|
| `AsBackgroundJob` | `bool` | `true` | `true` — cleanup job работает по расписанию. `false` — job `Disable()`; `IPartitionCleanupService` по-прежнему резолвится для ручного запуска |
| `ExecutionInterval` | `TimeSpan` | `4 ч` | Интервал повтора cleanup job (свойство по умолчанию — ровно 4 часа, без jitter; jitter добавляет только `UseProductionSettings()`) |

### Fluent-методы (`PgOutboxCleanupSettingsExtensions`)

| Метод | Эффект |
|---|---|
| `RunAsJob()` | `AsBackgroundJob = true` |
| `RunImmediately()` | `AsBackgroundJob = false` |
| `SetAsJob(bool asJob)` | Явно устанавливает `AsBackgroundJob` |
| `UseProductionSettings()` | `AsBackgroundJob = true`, retention `30 дней`, interval `4 ч + jitter 1–58 мин` |
| `UseTestSettings()` | `AsBackgroundJob = false`, 1 h |

Для cleanup нет `WithExecutionInterval` — для кастомного интервала задавайте свойство напрямую.

### Пример

```csharp
settings.CleanupSettings
    .RunAsJob();
settings.Partitions.Message.DropAfter(TimeSpan.FromDays(14)).RequireCompletedDeliveries();
settings.CleanupSettings.ExecutionInterval = TimeSpan.FromHours(2);
```
