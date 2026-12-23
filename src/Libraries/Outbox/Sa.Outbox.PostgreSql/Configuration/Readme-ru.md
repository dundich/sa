# Конфигурация

[English](Readme.md)

[← Sa.Outbox.PostgreSql](../Readme-ru.md)

Начните с подключения и одной группы. Сначала подберите параметры для неё, затем меняйте общие настройки.

## Где изменить настройку

| Задача | Где менять |
|---|---|
| Подключение, пул, `Search Path` | `WithDataSource(ds => ds.Options(...))` |
| Схема, имена таблиц, fill factor, миграция, очистка | `WithOutboxSettings(...)` (код) или `WithOutboxSettingsFromConfiguration("Sa:Outbox:Pg")` (appsettings) |
| Параметры одной группы: батч, локи, попытки, интервалы | секция `Outbox:DeliveryGroups:{group}` или callback `AddBatchConsumerSingleton` |
| Латентность опроса сразу всех групп | `WithPollingBudget(...)`, `WithPollingProfile(...)`, `WithPollingFromConfiguration(...)` |
| Тенанты | `WithTenants(...)` в `AddSaOutbox` / `AddSaOutboxUsingPostgreSql(pg, outbox)` |
| Сериализатор | `WithMessageSerializer(...)` — в ядре (общий) или в PG-провайдере |
| Обработчик permanent-ошибок | `WithPoisonHandler(...)` |
| Runtime: пауза, изменение настроек | `IOutboxConsumerManager` (`Pause` / `Resume` / `Apply`) |
| Свой scope расписания | один `scopeKey` в `AddSaOutboxUsingPostgreSql(scopeKey, pg, outbox)` |

## Оглавление

- [Подключение и привязка настроек](Registration-ru.md)
- [Имена таблиц и колонок](Tables-ru.md)
- [Создание партиций и сроки хранения](Maintenance-ru.md)
- [Размер пакета, аренда и повторы](Delivery-ru.md)
- [Профиль опроса очереди](Polling-ru.md)
- [Поля, сериализация и примеры](Examples-ru.md)

## Поток регистрации (DI)

### Порядок регистрации

`AddSaOutboxUsingPostgreSql` сначала собирает настройки и проверяет `Enabled`. Отключённый провайдер ничего не регистрирует. Для каждого активного ключа разрешена одна регистрация. Дополнительные параметры задаёт `ConfigureSaOutboxPostgreSql` до построения контейнера.

`WithConnectionString` задаёт подключение. Для общего источника данных используйте `WithDataSource()`. Схема берётся из `Search Path`, затем выполняются настройки в порядке регистрации. `WithSchema` меняет схему, а `WithTablePrefix("events")` задаёт имя таблицы задач `events` и базовое имя остальных таблиц.

Настройки хранилища и опроса создаются и проверяются отдельно для каждого ключа. Примеры приведены в [руководстве по регистрации](../Setup/Readme-ru.md).

### Где значения реально применяются

| Настройки | Потребитель | Эффект |
|---|---|---|
| `PgOutboxTableSettings` | `SqlOutboxBuilder` (все SQL-шаблоны) и `Partitional/Setup.cs` | Имена схемы / таблиц / колонок подставляются во все SQL-выражения; создание таблиц использует `PartByList` (tenant + part / consumer group), `TimestampAs` и `WithFillFactor` из этих настроек |
| `PgOutboxMigrationSettings` | `AddPartMigrationSchedule` → migration job из `Sa.Partitional.PostgreSql` | Job `StartImmediate()` + `EveryTime(ExecutionInterval)`; за один прогон гарантирует существование дневных партиций на сегодня .. сегодня + `ForwardDays − 1`; `AsBackgroundJob = false` → job `Disable()` (остаётся резолвимым через `IPartitionMigrationService` для ручного запуска) |
| `PgOutboxCleanupSettings` | `AddPartCleanupSchedule` → cleanup job из `Sa.Partitional.PostgreSql` | Job выполняется `EveryTime(ExecutionInterval)`; за один прогон дропает партиции старше `now − DropPartsAfterRetention` по всем таблицам outbox; `AsBackgroundJob = false` → job `Disable()` (остаётся резолвимым через `IPartitionCleanupService`) |
| `PgOutboxConsumeSettings` | `OutboxTaskLoader` | Нижняя граница сохранённого offset по группе консьюмеров — см. секцию `PgOutboxConsumeSettings` |
