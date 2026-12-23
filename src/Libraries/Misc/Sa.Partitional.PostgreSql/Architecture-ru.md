# Устройство модуля

[← Sa.Partitional.PostgreSql](Readme-ru.md) · [English](Architecture.md)

## Свойства

Библиотека собирает всё необходимое для партиционирования в трёх типах настроек, fluent builder и трёх публичных сервисах. Ниже — обзор возможностей со ссылками на детали.

### Управление партициями

- **Авто-миграция** — фоновая задача заранее создаёт будущые партии, чтобы INSERT не пропускался на CREATE. [`PartitionMigrationSettings`](Maintenance-ru.md#migration), [`IPartitionMigrationService`](Services-ru.md#api-migration)
- **Защита от промахов.** «Промах» — INSERT в партицию, которой ещё нет: либо ошибка вставки, либо (с `WithDefaultPartition()`) попадание в catch-all. Миграция создаёт партиции заранее — на несколько дней/месяцев вперёд (`ForwardDays`), поэтому трафик не застывает «в пустоту». [`PartitionMigrationSettings`](Maintenance-ru.md#migration)
- **Авто-очистка** — выводит старые партии из оборота: [`Drop`](Maintenance-ru.md#cleanup-mode-drop) (удаление) или [`Archive`](Maintenance-ru.md#cleanup-mode-archive) (перемещение в архивную схему). [`PartitionCleanupSettings`](Maintenance-ru.md#cleanup), [`IPartitionCleanupService`](Services-ru.md#api-cleanup)
- **In-memory кэш** метаданных партий — проверка не ходит в базу при каждой операции. [`PartitionCacheSettings`](Maintenance-ru.md#partcache)
- **Программный контроль** — [`IPartitionManager`](Services-ru.md#api-manager): `MigrateAsync`, `EnsurePartsAsync`, ручное управление окном.
- **Адоптация существующей таблицы** — [`AdoptTable`](Strategies-ru.md#адоптация-существующей-обычной-таблицы) один раз конвертирует обычную таблицу с данными и дальше управляет её партициями.

### Fluent Builder

- **Range- и list-партиционирование**, комбинируемые иерархически до любого уровня вложенности. [`Поддерживаемые стратегии`](Strategies-ru.md#поддерживаемые-стратегии)
- **Несколько уровней** на одной таблице: `PartByList` + `PartByRange` + `TimestampAs`. [`Fluent Builder API`](Tables-ru.md#fluent-builder-api)
- **Тюнинг**: `WithFillFactor`, `WithPartSeparator`, `WithPartTablePostfix`, пользовательские constraint и post-SQL хуки.

### Дефолтная партиция

- **Catch-all** для строк, которые не подошли ни одной партиции, через `WithDefaultPartition()`. [`Fluent Builder API`](Tables-ru.md#fluent-builder-api)
- Нужна, когда в таблицу пишут сторонние сервисы, не знающие о партиционировании: пока нужной партиции ещё нет, такие строки складываются в `def$`, а не ломают вставку. [`Быстрый старт`](Readme-ru.md)
- **Снимает конфликт при создании партиции.** Когда фоновая миграция создаёт настоящую партицию, PostgreSQL отказывается, если в `def$` уже лежат строки, подходящие под новую партицию. Библиотека переносит их из `def$` в новую партицию без коллизий — через промежуточную таблицу в рамках транзакции — поэтому catch-all не блокирует последующие миграции. [`Особенности поведения`](Maintenance-ru.md#особенности-поведения)

### Режимы очистки

- **Drop** — физическое удаление (`DROP TABLE`). Подходит для временных данных (outbox, audit, логи). [`CleanupMode = Drop`](Maintenance-ru.md#cleanup-mode-drop)
- **Archive** — перемещение в отдельную схему (`ALTER TABLE ... SET SCHEMA`). Архивная схема создаётся автоматически, таблица сохраняет имя. [`CleanupMode = Archive`](Maintenance-ru.md#cleanup-mode-archive)

### Именованные модули

- Каждый модуль — свои таблицы, кэш, планировщики миграции и очистки. Можно разделить по БД (`AddDataSource`) или по бизнес-логике (ключевой `AddSaPartitional("name", ...)`). [`Быстрый старт`](Readme-ru.md)

### Настройки

- Привязка к [`конфигурации`](Registration-ru.md#настройка--конвейер-options) или [`коду`](Maintenance-ru.md#настройки-через-код--полный-перечень) — единый конвейер `Microsoft.Extensions.Options` по одному именованному экземпляру на модуль.
- Все три тип настроек: [`PartitionCacheSettings`](Maintenance-ru.md#partcache), [`PartitionMigrationSettings`](Maintenance-ru.md#migration), [`PartitionCleanupSettings`](Maintenance-ru.md#cleanup).

### Общая информация

- **Весь расчёт в UTC** — имени партий, границы диапазонов, окно кэша не зависят от часового места хоста. [`Особенности поведения`](Maintenance-ru.md#особенности-поведения)
- Ручная и фоновая очистка и миграция сбрасывают локальный кеш даже после частичного изменения таблиц. Другие процессы могут видеть старые данные до истечения `CacheTtl`.
- Форматы имени партий — в [`Соглашениях об именовании`](Services-ru.md#соглашения-об-именовании).

## Документация

| Документ | Содержимое |
|----------|-----------|
| [Guide](Guide.md) | Подробная настройка, DSL builder'а, `StrOrNum`, диапазоны дат, сгенерированный DDL |
| [API Reference](ApiReference.md) | Сигнатуры интерфейсов, диаграмма архитектуры, внутренние компоненты |

## Архитектура

```
┌─────────────────────┐
│  IPartitionManager  │  ← Публичная точка входа
├─────────────────────┤
│  IPartitionMigrationService  │  ← Пре-создание будущих партиций
│  IPartitionCleanupService│  ← Удаление старых партиций
├─────────────────────┤
│  IPartRepository    │  ← Выполнение DDL (CREATE/DROP PARTITION)
│  ISqlBuilder        │  ← Генерация SQL-шаблонов
│  IPartCache         │  ← In-memory кэш метаданных
├─────────────────────┤
│  MigrationJob       │  ← IJob обёртка для Sa.Schedule
│  PartCleanupJob     │  ← IJob обёртка для Sa.Schedule
└─────────────────────┘
```

## Зависимости

- `Sa.Data.PostgreSql` — обёртка Npgsql со стратегией повторов
- `Sa.Schedule` — инфраструктура фоновых задач
