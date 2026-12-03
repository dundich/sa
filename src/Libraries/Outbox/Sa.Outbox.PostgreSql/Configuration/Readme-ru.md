# Конфигурация

**Русский** | [English](Readme.md)

## Содержание

- [Обзор](#обзор)
- [Поток регистрации (DI)](#поток-регистрации-di)
- [IPgOutboxConfiguration](#ipgoutboxconfiguration)
- [PgOutboxSettings](#pgoutboxsettings)
- [PgOutboxTableSettings](#pgoutboxtablesettings)
- [PgOutboxMigrationSettings](#pgoutboxmigrationsettings)
- [PgOutboxCleanupSettings](#pgoutboxcleanupsettings)
- [PgOutboxConsumeSettings](#pgoutboxconsumesettings)
- [PgOutboxDeliveryOptions](#pgoutboxdeliveryoptions) — настройки группы из секции
- [PgPollingSettings](#pgpollingsettings) — профили опроса и бюджетирование
- [OutboxFieldDefaults](#outboxfielddefaults)
- [Сериализация](#сериализация)
- [Примеры использования](#примеры-использования)
- [Cheat sheet: где что менять](#cheat-sheet-где-что-менять)

## Cheat sheet: где что менять

| Задача | Где менять |
|---|---|
| Подключение, пул, `Search Path` | `WithDataSource(ds => ds.Options(...))` |
| Схема, имена таблиц, fill factor, миграция, очистка | `WithOutboxSettings(...)` (код) или `WithOutboxSettingsFromConfiguration("Sa:Outbox:Pg")` (appsettings) |
| Параметры одной группы: батч, локи, попытки, интервалы | секция `Outbox:DeliveryGroups:{group}` или callback `AddDelivery` |
| Латентность опроса сразу всех групп | `WithPollingBudget(...)`, `WithPollingProfile(...)`, `WithPollingFromConfiguration(...)` |
| Тенанты | `WithTenants(...)` в `AddSaOutbox` / `AddSaOutboxUsingPostgreSql(configureOutbox: ...)` |
| Сериализатор | `WithMessageSerializer(...)` — в ядре (общий) или в PG-провайдере |
| Обработчик permanent-ошибок | `WithPoisonHandler(...)` |
| Runtime: пауза, изменение настроек | `IOutboxConsumerManager` (`Pause` / `Resume` / `Apply`) |
| Свой scope расписания | один `scopeKey` в `AddSaOutboxUsingPostgreSql(pg, outbox, scopeKey)` |

## Обзор

---

## Поток регистрации (DI)

### Цепочка входа

```
services.AddSaOutboxUsingPostgreSql(configure)   // корень пакета: Setup.cs (public)
  → AddOutboxSqlBuilder(configure)               // SqlBuilder/Setup.cs (internal)
      → AddPgOutboxSettings(configure)           // Configuration/Setup.cs (internal)
```

`AddPgOutboxSettings` создаёт объект конфигурации и применяет значения по умолчанию **до** делегата пользователя:

```csharp
var configuration = new PgOutboxConfiguration(services);

configuration.WithOutboxSettings();   // ①
configuration.WithDataSource();       // ②

configure?.Invoke(configuration);     // ③ делегат пользователя — всегда выполняется последним
```

### Сериализатор по умолчанию

Сериализация — забота ядра: `AddSaOutbox` регистрирует
`Sa.Outbox.Serialization.JsonOutboxMessageSerializer` через `TryAddSingleton`, а провайдер резолвит
из DI `Sa.Outbox.Serialization.IOutboxMessageSerializer`. После делегата пользователя
`AddPgOutboxSettings` добавляет мост совместимости: если сериализатор зарегистрирован под старым
провайдерским типом `Sa.Outbox.PostgreSql.Serialization.IOutboxMessageSerializer`, а core-сервиса
нет, core-сервис резолвит этот инстанс; иначе используется JSON-сериализатор. Сериализатор,
зарегистрированный раньше в вашем коде (или другим провайдером), тоже перекрывает fallback.

### ① Настройки outbox

`WithOutboxSettings(configure)`:

1. Если делегат передан, он регистрируется как singleton типа `Action<IServiceProvider, PgOutboxSettings>`.
2. `RegisterOutboxSettings()` регистрирует singleton `PgOutboxSettings` через **фабрику** (объект создаётся лениво при первом обращении, один на контейнер):
   - `new PgOutboxSettings()` — все четыре поднастройки стартуют как `new()`.
   - **Авто-наследование схемы**: фабрика резолвит `IPgDataSource` и читает `GetSearchPath()` (ключ Npgsql `Search Path` из connection string, либо `"public"`, если ключ отсутствует/непарсируется). Если значение не пусто, оно применяется как `settings.TableSettings.WithSchema(...)`. Это выполняется **до** делегатов пользователя, поэтому `WithSchema("x")` пользователя всегда перебивает search path соединения.
   - Затем **все** зарегистрированные делегаты `Action<IServiceProvider, PgOutboxSettings>` вызываются на этом едином инстансе в порядке регистрации. Последняя запись побеждает по каждому свойству.
3. `RegisterComponentSettings()` регистрирует ещё четыре singleton'а как **проекции** `PgOutboxSettings`:

   | Регистрируемый тип | Проецирует |
   |---|---|
   | `PgOutboxTableSettings` | `PgOutboxSettings.TableSettings` |
   | `PgOutboxMigrationSettings` | `PgOutboxSettings.MigrationSettings` |
   | `PgOutboxCleanupSettings` | `PgOutboxSettings.CleanupSettings` |
   | `PgOutboxConsumeSettings` | `PgOutboxSettings.ConsumeSettings` |

   Все через `TryAddSingleton`, поэтому любой внедрённый `PgOutboxMigrationSettings` — это тот самый объект, что и `PgOutboxSettings.MigrationSettings`.

### ② Источник данных

`WithDataSource(configure)` делегирует в `AddSaPostgreSqlDataSource(configure)` из `Sa.Data.PostgreSql`, который регистрирует источник данных на стандартном конвейере `Microsoft.Extensions.Options`:

- Поверхность конфигурации — плоский тип опций `PgDataSourceOptions`, единственное свойство — `ConnectionString`; пулинг, таймауты и search path задаются внутри самой строки.
- «Голый» вызов в шаге ② (без callback'а) идемпотентен: `AddOptions<T>` регистрирует свою инфраструктуру через `TryAdd`, а регистрации нормализатора / валидатора / фабрики дедуплицируются через `TryAddEnumerable`, поэтому повторный «голый» вызов ничего не добавляет. Именно настраивающий вызов `WithDataSource(configure)` из шага ③ — первый *настраивающий* — добавляет `Configure`-callback'и / привязку секции, и, поскольку выполняется последним, имеет последнее слово в значении опций.
- `IPgDataSource` регистрируется как singleton; его фабрика при первом resolve читает `IOptions<PgDataSourceOptions>.Value` (что прогоняет валидаторы): непустой `ConnectionString` строит собственный `NpgsqlDataSource`, пустая строка — фолбэк на `NpgsqlDataSource`, зарегистрированный в DI (общий pool соединений — обёртка не dispose его), ни того ни другого → `OptionsValidationException`.
- Ключ `Search Path` в connection string (или `"public"`, если отсутствует или не разбирается) — источник авто-наследования схемы из шага ①.

### ③ Делегат пользователя

Ваш `configure`-делегат выполняется **последним** (после всех значений по умолчанию). Его три публичных метода:

- `WithMessageSerializer(...)` — удаляет все существующие регистрации core-интерфейса `Sa.Outbox.Serialization.IOutboxMessageSerializer` (`RemoveAll`) и добавляет ровно одну новую (`TryAddSingleton`), поэтому всегда перебивает JSON-fallback ядра. Старый провайдерский интерфейс принимается как подтип, так что существующая реализация продолжает работать.
- `WithOutboxSettings(userAction)` — дописывает ваш делегат в зарегистрированный список `Action<IServiceProvider, PgOutboxSettings>`; он выполнится после ранее зарегистрированных делегатов.
- `WithDataSource(configure)` — делегирует в `AddSaPostgreSqlDataSource(configure)`. Вызов в шаге ② «голый», поэтому это первый *настраивающий* вызов: именно его `Configure`-callback'и / привязка секции (`Options(...)` / `FromConfiguration(...)` в том же delegate'е) задают `PgDataSourceOptions`. Второй настраивающий вызов на той же service collection (например, прямой `services.AddSaPostgreSqlDataSource(configure)` раньше в коде) бросает `InvalidOperationException` — иначе два `Configure`-callback'а наслоились бы на один unnamed-инстанс опций и настройки тихо слитались бы.

### Где значения реально применяются

| Настройки | Потребитель | Эффект |
|---|---|---|
| `PgOutboxTableSettings` | `SqlOutboxBuilder` (все SQL-шаблоны) и `Partitional/Setup.cs` | Имена схемы / таблиц / колонок подставляются во все SQL-выражения; создание таблиц использует `PartByList` (tenant + part / consumer group), `TimestampAs` и `WithFillFactor` из этих настроек |
| `PgOutboxMigrationSettings` | `AddPartMigrationSchedule` → migration job из `Sa.Partitional.PostgreSql` | Job `StartImmediate()` + `EveryTime(ExecutionInterval)`; за один прогон гарантирует существование дневных партиций на сегодня .. сегодня + `ForwardDays − 1`; `AsBackgroundJob = false` → job `Disabled()` (остаётся резолвимым через `IMigrationService` для ручного запуска) |
| `PgOutboxCleanupSettings` | `AddPartCleanupSchedule` → cleanup job из `Sa.Partitional.PostgreSql` | Job выполняется `EveryTime(ExecutionInterval)`; за один прогон дропает партиции старше `now − DropPartsAfterRetention` по всем таблицам outbox; `AsBackgroundJob = false` → job `Disabled()` (остаётся резолвимым через `IPartCleanupService`) |
| `PgOutboxConsumeSettings` | `OutboxTaskLoader` | Нижняя граница сохранённого offset по группе консьюмеров — см. секцию `PgOutboxConsumeSettings` |

---

## IPgOutboxConfiguration

Публичная fluent-поверхность, получаемая как аргумент `configure` у `AddSaOutboxUsingPostgreSql(...)`.

| Метод | Назначение |
|---|---|
| `WithMessageSerializer(Func<IServiceProvider, IOutboxMessageSerializer>)` | Заменить сериализатор фабрикой, резолвимой из DI |
| `WithMessageSerializer<TService>(TService instance)` | Заменить сериализатор заранее созданным инстансом |
| `WithMessageSerializer<TService>()` | Зарегистрировать тип сериализатора с parameterless-конструктором |
| `WithOutboxSettings(Action<IServiceProvider, PgOutboxSettings>?)` | Зарегистрировать делегат, настраивающий `PgOutboxSettings` (таблицы / миграция / очистка / consume) |
| `WithOutboxSettingsFromConfiguration(string)` *(extension)* | Забиндить скалярную часть `PgOutboxSettings` из секции `IConfiguration` (см. `PgOutboxOptions`) |
| `WithPolling(Action<IServiceProvider, PgPollingSettings>?)` | Зарегистрировать дефолтный профиль опроса для всех групп (см. `PgPollingSettings`); без вызова сервис не регистрируется |
| `WithPollingBudget(TimeSpan)` / `WithPollingProfile(PgPollingProfile)` *(extensions)* | Задать тот же профиль из одного числа или пресета |
| `WithPollingFromConfiguration(string)` *(extension)* | Забиндить профиль опроса из секции `IConfiguration` (см. `PgPollingOptions`) |
| `WithDataSource(Action<IDataSourceBuilder>?)` | Настроить источник данных PostgreSQL (connection string): секция через `FromConfiguration`, конвейер опций через `Options(...)` |

Все методы возвращают тот же `IPgOutboxConfiguration` для цепочки.

### `WithMessageSerializer` — три перегрузки

Каждая перегрузка сначала удаляет все существующие регистрации core-интерфейса `IOutboxMessageSerializer` (`RemoveAll`), затем добавляет ровно одну — поэтому любая перегрузка всегда заменяет JSON-fallback ядра. Сериализатор — общий сервис ядра: заданный здесь, он используется и другим провайдером в том же контейнере.

| Перегрузка | Регистрация в DI | Когда использовать |
|---|---|---|
| `Func<IServiceProvider, IOutboxMessageSerializer>` | `TryAddSingleton` с фабрикой | Сериализатор зависит от DI — например, читает опции из `IConfiguration` или получает source-generated `JsonSerializerContext` из контейнера |
| `TService instance` (`TService : class, IOutboxMessageSerializer`) | `TryAddSingleton` с инстансом | У вас уже есть готовый сериализатор (кастомные опции, зависимости в конструкторе); используется напрямую, без резолвинга из DI |
| `TService` (`TService : class, IOutboxMessageSerializer`) | `TryAddSingleton<IOutboxMessageSerializer, TService>` | Простой stateless-сериализатор с parameterless-конструктором. XML-документация называет это «transient», но код регистрирует **singleton** — один инстанс на жизнь контейнера |

### `WithOutboxSettings`

Принимает опциональный `Action<IServiceProvider, PgOutboxSettings>`. Если делегат не null, он сохраняется как singleton и затем применяется внутри фабрики `PgOutboxSettings` (см. Поток регистрации ①). Параметр `IServiceProvider` доступен, если при настройке нужно почитать другие зарегистрированные сервисы (например, `IConfiguration`).

### `WithDataSource`

Принимает опциональный callback `Action<IDataSourceBuilder>` и делегирует его в `AddSaPostgreSqlDataSource(...)` из `Sa.Data.PostgreSql` — секция приходит через `FromConfiguration(...)`, конвейер опций — через `Options(...)`; полный конвейер (нормализация, валидация, `ValidateOnStart()`) описан в её [readme](../../../Data/Sa.Data.PostgreSql/Readme-ru.md). Единственная опция — `ConnectionString`; пулинг и прочие опции Npgsql настраиваются внутри самой строки (например, `Minimum Pool Size`, `Maximum Pool Size`, `Search Path`, `Timeout`). `Search Path` дополнительно управляет авто-наследованием схемы outbox-таблиц (шаг ①); пустая строка переиспользует `NpgsqlDataSource`, зарегистрированный в DI, вместо открытия второго pool'а.

### `WithPolling` и пресеты

Позволяет задать **дефолты опроса сразу для всех consumer-групп** провайдера, не переписывая `configure`-callback у каждого `AddDelivery`. Значения — не override: секция группы и её callback применяются позже и побеждают.

| Метод | Что задаёт |
|---|---|
| `WithPollingBudget(TimeSpan)` | Всё из одного числа: SLA «опубликовали → начали обрабатывать» для простаивающей группы |
| `WithPollingProfile(PgPollingProfile)` | Готовый пресет `Quiet` / `Balanced` / `Responsive` |
| `WithPolling((sp, s) => ...)` | Ручная настройка `PgPollingSettings` (включая `WithBatchingWindow`, `WithPerTenantParallelism`, `Disable`) |
| `WithPollingFromConfiguration(path)` | Профиль/бюджет/явные значения из секции `IConfiguration` (`PgPollingOptions`) |

```csharp
services.AddSaOutboxUsingPostgreSql(cfg => cfg
    .WithDataSource(ds => ds.Options(o => o.Configure(x => x.ConnectionString = cs)))
    .WithPollingBudget(TimeSpan.FromMinutes(1)));   // ≤ 1 мин для всех групп
```

```jsonc
// appsettings.json — латентность меняется без релиза
{
  "Sa": {
    "Outbox": {
      "Pg": {
        "Polling": {
          "Budget": "00:01:00",
          // либо "Profile": "Quiet",
          "Interval": "00:00:10"   // явное значение побеждает профиль/бюджет
        }
      }
    }
  }
}
```

```csharp
.WithPollingFromConfiguration("Sa:Outbox:Pg:Polling")
```

> Если ни один из этих методов не вызван, `PgPollingSettings` в контейнере отсутствует и поведение провайдера побитово прежнее (ядро `OutboxDefaults` + секция + callback).

---

## PgOutboxSettings

Корневой объект настроек (public, sealed). Все четыре свойства **get-only** и инициализируются `new()`; объект поднастроек нельзя заменить — его только мутируют через свойства или fluent-методы.

```
PgOutboxSettings
├── TableSettings    (PgOutboxTableSettings)    — схема, шесть таблиц, имена колонок, fill factors
├── MigrationSettings (PgOutboxMigrationSettings) — расписание создания партиций
├── CleanupSettings   (PgOutboxCleanupSettings)  — расписание дропа старых партиций
└── ConsumeSettings   (PgOutboxConsumeSettings)  — минимальные offsets по группам консьюмеров
```

| Свойство | Тип | По умолчанию | Описание |
|---|---|---|---|
| `TableSettings` | `PgOutboxTableSettings` | `new()` | Схема и все шесть outbox-таблиц (имена, колонки, fill factors) |
| `MigrationSettings` | `PgOutboxMigrationSettings` | `new()` | Как часто и насколько вперёд работает миграция партиций |
| `CleanupSettings` | `PgOutboxCleanupSettings` | `new()` | Как часто дропаются старые партиции и окно retention |
| `ConsumeSettings` | `PgOutboxConsumeSettings` | `new()` | Минимальные offsets по группам консьюмеров |

> Примечание: XML-комментарий класса также упоминает «serialization, caching» — таких поднастроек в этом классе нет; формулировка устарела.

### Настройки из конфигурации — `PgOutboxOptions`

Скалярную часть настроек можно держать в `appsettings.json` вместо кода:

```jsonc
{
  "Sa": {
    "Outbox": {
      "Pg": {
        "Schema": "messaging",
        "Tables": {
          "TaskQueue": { "TableName": "outbox", "FillFactor": 70 },
          "Message":   { "TableName": "outbox__msg$" }
        },
        "Migration": { "ForwardDays": 3, "ExecutionInterval": "06:00:00" },
        "Cleanup":   { "DropPartsAfterRetention": "30.00:00:00", "CleanupMode": "Drop" }
      }
    }
  }
}
```

```csharp
.AddSaOutboxUsingPostgreSql(cfg => cfg
    .WithDataSource(...)
    .WithOutboxSettingsFromConfiguration("Sa:Outbox:Pg"))
```

Биндится только скалярная поверхность: `Schema`, `UseDefaultPartition`, имена и fill factor шести таблиц, расписания миграции и очистки. Определения колонок (`Fields.*`) остаются кодом — это сырые SQL-фрагменты, вставляемые в DDL дословно. Отсутствующая секция — no-op; непригодное значение (например, `FillFactor` вне 10–100) падает на старте при валидации.

---

## PgOutboxTableSettings

### Топ-уровневые свойства

| Свойство | Тип | По умолчанию | Описание |
|---|---|---|---|
| `DatabaseSchemaName` | `string` | `"public"` | Схема, в которой живут все шесть outbox-таблиц. Авто-наследуется из `Search Path` соединения до пользовательской настройки; задайте явно, чтобы переопределить |
| `TaskQueue` | `TaskQueueTable` | `new()` | Активная очередь задач (read-write, `SKIP LOCKED`) — имя таблицы = базовое имя |
| `Message` | `MessageTable` | `new()` | Исходные сообщения (read-only, цель bulk BINARY COPY) |
| `Delivery` | `DeliveryTable` | `new()` | История доставок (read-only) |
| `Error` | `ErrorTable` | `new()` | Перманентные ошибки доставки |
| `Type` | `TypeTable` | `new()` | Реестр типов сообщений (type id ↔ имя); **нет свойства `FillFactor`** |
| `Offset` | `OffsetTable` | `new()` | Offsets по группам консьюмеров (advisory-лок); **нет свойства `FillFactor`** |

Публичный static-вложенный класс `Defaults` хранит две константы имён: `DatabaseSchemaName = "public"` и `DatabaseTableName = "outbox"` (базовое имя таблицы, от которого выводятся все шесть имён).

### Таблицы

| Свойство настроек | Класс | Имя таблицы по умолчанию | Суффикс | `FillFactor` по умолчанию | Роль |
|---|---|---|---|---|---|
| `TaskQueue` | `TaskQueueTable` | `outbox` | — | `65` | Активная очередь задач, read-write (`SKIP LOCKED`); 35% свободного места оставляет запас под in-place-обновления |
| `Message` | `MessageTable` | `outbox__msg$` | `__msg$` | `100` | Исходные сообщения, append-only (BINARY COPY), не обновляются никогда |
| `Delivery` | `DeliveryTable` | `outbox__log$` | `__log$` | `100` | История доставок, read-only |
| `Error` | `ErrorTable` | `outbox__error$` | `__error$` | `100` | Перманентные ошибки, read-only |
| `Type` | `TypeTable` | `outbox__type$` | `__type$` | — (нет свойства) | Реестр типов; создаётся вспомогательным SQL `SqlCreateTypeTable` (обычный `CREATE TABLE IF NOT EXISTS`, fill factor по умолчанию PostgreSQL) |
| `Offset` | `OffsetTable` | `outbox__offset$` | `__offset$` | — (нет свойства) | Offsets по группе консьюмеров + тенанту; создаётся вспомогательным SQL `SqlCreateOffsetTable` |

Все сеттеры `FillFactor` валидируют значение: `ArgumentOutOfRangeException` вне диапазона `1..100` (ограничение PostgreSQL).

### Колонки

Каждая таблица содержит get-only объект `Fields` с одним string-свойством на колонку; каждое свойство по умолчанию равно соответствующей константе `OutboxFieldDefaults`. Метод `Fields.All()` возвращает точные определения колонок PostgreSQL, используемые при создании таблицы.

#### Таблица сообщений (`__msg$`) — 10 колонок

| Свойство | Имя по умолчанию | Определение колонки | Описание |
|---|---|---|---|
| `MsgSeq` | `msg_seq` | `BIGSERIAL NOT NULL` | Порядок вставки, назначаемый базой (C2) — курсор потребления живёт на этой колонке, никогда на v7-идентификаторе |
| `MsgId` | `msg_id` | `UUID NOT NULL` | Id сообщения — UUID v7, генерируется приложением; sort-ключ партиционирования |
| `TenantId` | `tenant_id` | `INT NOT NULL DEFAULT 0` | Id тенанта; первый ключ партиционирования |
| `MsgPart` | `msg_part` | `TEXT NOT NULL` | Часть (part) сообщения; второй ключ партиционирования |
| `MsgPayloadId` | `msg_payload_id` | `TEXT NOT NULL DEFAULT ''` | Опциональный payload id, передаваемый публикатором |
| `MsgPayloadType` | `msg_payload_type` | `BIGINT NOT NULL DEFAULT 0` | Хэш типа payload (murmurHash3), совпадает с реестром `__type$` |
| `MsgPayload` | `msg_payload` | `BYTEA NOT NULL` | Сериализованный payload сообщения |
| `MsgPayloadSize` | `msg_payload_size` | `INT NOT NULL DEFAULT 0` | Размер payload в байтах |
| `MsgTraceId` | `msg_trace_id` | `UUID NOT NULL DEFAULT '{Guid.Empty}'` | Trace id, переданный вызывающим кодом или сгенерированный; непустой в каждой строке, которую пишет эта версия; `GetByTraceIdAsync` отвечает по нему сканом в окне tenant + даты — отдельного индекса у колонки нет |
| `MsgCreatedAt` | `msg_created_at` | `BIGINT NOT NULL DEFAULT 0` | Время создания (unix-секунды); timestamp-колонка партиционирования |

И `msg_id`, и сгенерированный `msg_trace_id` берутся из `Sa.Outbox.IdGen.IOutboxIdGenerator`
(по умолчанию UUID v7; замените его DI-регистрацией в любом месте контейнера — дефолтный
добавляется только если регистрации нет). Публикатор вызывает его один раз на сообщение для
trace id, затем провайдер вызывает его ещё раз при записи строки, поэтому два `UUID` — **разные**
значения с одинаковым префиксом времени.

#### Таблица очереди задач (`outbox`) — 18 колонок

| Свойство | Имя по умолчанию | Определение колонки | Описание |
|---|---|---|---|
| `TaskId` | `task_id` | `BIGSERIAL NOT NULL` | Surrogate id задачи |
| `ConsumerGroup` | `consumer_group` | `TEXT NOT NULL` | Группа консьюмеров; второй ключ партиционирования |
| `TaskLockExpiresOn` | `task_lock_expires_on` | `BIGINT NOT NULL DEFAULT 0` | TTL блокировки (unix-секунды) — конкуренты на `SKIP LOCKED` пропускают строки, у которых лок ещё действует |
| `TaskTransactId` | `task_transact_id` | `TEXT NOT NULL DEFAULT ''` | Id транзакции / корреляции воркера, обрабатывающего задачу |
| `MsgSeq` | `msg_seq` | `BIGINT NOT NULL DEFAULT 0` | Исходный `msg_seq` (денормализован) — загружается вместе с задачей и возвращается `SqlLoadConsumerGroup` как новый курсор |
| `MsgId` | `msg_id` | `UUID NOT NULL` | Ссылка на исходное сообщение (v7 UUID) |
| `MsgPart` | `msg_part` | `TEXT NOT NULL` | Часть сообщения (денормализована) |
| `TenantId` | `tenant_id` | `INT NOT NULL DEFAULT 0` | Id тенанта; первый ключ партиционирования |
| `MsgPayloadId` | `msg_payload_id` | `TEXT NOT NULL DEFAULT ''` | Payload id (денормализован) |
| `MsgPayloadType` | `msg_payload_type` | `BIGINT NOT NULL DEFAULT 0` | Хэш типа (денормализован) |
| `MsgCreatedAt` | `msg_created_at` | `BIGINT NOT NULL DEFAULT 0` | Время создания сообщения (денормализовано) |
| `DeliveryId` | `delivery_id` | `BIGINT NOT NULL DEFAULT 0` | Id записи доставки в `__log$` |
| `DeliveryAttempt` | `delivery_attempt` | `INT NOT NULL DEFAULT 0` | Счётчик попыток доставки |
| `DeliveryStatusCode` | `delivery_status_code` | `INT NOT NULL DEFAULT 0` | Код статуса доставки; `0` = `DeliveryStatusCode.Pending` |
| `DeliveryStatusMessage` | `delivery_status_message` | `TEXT NOT NULL DEFAULT ''` | Текстовый статус / сообщение об ошибке |
| `DeliveryCreatedAt` | `delivery_created_at` | `BIGINT NOT NULL DEFAULT 0` | Время завершения или переноса доставки (unix-секунды) |
| `ErrorId` | `error_id` | `BIGINT NOT NULL DEFAULT 0` | Ссылка на запись `__error$` для перманентных сбоев |
| `TaskCreatedAt` | `task_created_at` | `BIGINT NOT NULL DEFAULT 0` | Время создания задачи; timestamp-колонка партиционирования |

#### Таблица доставки (`__log$`) — 12 колонок

| Свойство | Имя по умолчанию | Определение колонки | Описание |
|---|---|---|---|
| `DeliveryId` | `delivery_id` | `BIGSERIAL NOT NULL` | Id записи доставки |
| `DeliveryStatusCode` | `delivery_status_code` | `INT NOT NULL DEFAULT 0` | Итоговый статус доставки; `0` = `Pending` |
| `DeliveryStatusMessage` | `delivery_status_message` | `TEXT NOT NULL DEFAULT ''` | Сообщение статуса / об ошибке |
| `MsgPayloadId` | `msg_payload_id` | `TEXT NOT NULL DEFAULT ''` | Payload id |
| `TenantId` | `tenant_id` | `INT NOT NULL DEFAULT 0` | Тенант; первый ключ партиционирования |
| `ConsumerGroup` | `consumer_group` | `TEXT NOT NULL` | Группа консьюмеров; второй ключ партиционирования |
| `TaskId` | `task_id` | `BIGINT NOT NULL DEFAULT 0` | Id исходной задачи |
| `TaskCreatedAt` | `task_created_at` | `BIGINT NOT NULL DEFAULT 0` | Время создания задачи |
| `TaskTransactId` | `task_transact_id` | `TEXT NOT NULL DEFAULT ''` | Id транзакции воркера |
| `TaskLockExpiresOn` | `task_lock_expires_on` | `BIGINT NOT NULL DEFAULT 0` | TTL блокировки на момент доставки |
| `ErrorId` | `error_id` | `BIGINT NOT NULL DEFAULT 0` | Ссылка на `__error$`, если доставка завершилась перманентной ошибкой |
| `DeliveryCreatedAt` | `delivery_created_at` | `BIGINT NOT NULL DEFAULT 0` | Время создания доставки; timestamp-колонка партиционирования |

#### Таблица ошибок (`__error$`) — 4 колонки

| Свойство | Имя по умолчанию | Определение колонки | Описание |
|---|---|---|---|
| `ErrorId` | `error_id` | `BIGINT NOT NULL` | Id записи об ошибке |
| `ErrorType` | `error_type` | `TEXT NOT NULL` | Имя типа ошибки |
| `ErrorMessage` | `error_message` | `TEXT NOT NULL DEFAULT ''` | Сообщение об ошибке |
| `ErrorCreatedAt` | `error_created_at` | `BIGINT NOT NULL DEFAULT 0` | Время создания; timestamp-колонка партиционирования |

#### Таблица типов (`__type$`) — 2 колонки

| Свойство | Имя по умолчанию | Определение колонки | Описание |
|---|---|---|---|
| `TypeId` | `type_id` | `BIGINT NOT NULL` | Хэш типа (murmurHash3) — первичный ключ |
| `TypeName` | `type_name` | `TEXT NOT NULL` | Полное имя типа |

#### Таблица offsets (`__offset$`) — 5 колонок

| Свойство | Имя по умолчанию | Определение колонки | Описание |
|---|---|---|---|
| `ConsumerGroup` | `consumer_group` | `TEXT` (nullable) | Id группы консьюмеров — часть первичного ключа |
| `TenantId` | `tenant_id` | `INT NOT NULL DEFAULT 0` | Тенант — часть первичного ключа |
| `GroupOffset` | `group_offset` | `UUID NOT NULL DEFAULT '{Guid.Empty}'` | Легаси-курсор (UUID v7) — остаётся для бесшовной раскатки, этой версией не читается, удаляется отдельным версией-контрактом |
| `GroupOffsetSeq` | `group_offset_seq` | `BIGINT NOT NULL DEFAULT 0` | Живой курсор (C2) — последний потреблённый `msg_seq`; читается и продвигается только через эту колонку |
| `GroupUpdatedAt` | `group_updated_at` | `TIMESTAMP WITH TIME ZONE DEFAULT NOW()` | Время последнего обновления offset |

### Fluent-методы (`PgOutboxTableSettingsExtensions`)

| Метод | Эффект |
|---|---|
| `GetQualifiedMsgTableName()` / `GetQualifiedDeliveryTableName()` / `GetQualifiedTypeTableName()` / `GetQualifiedOffsetTableName()` / `GetQualifiedErrorTableName()` / `GetQualifiedTaskTableName()` | Возвращают `"{DatabaseSchemaName}.\"{table}\""` для соответствующей таблицы — ровно тот формат, который используется во всех генерируемых SQL |
| `UseBaseTableName(string baseTableName)` | Переименовывает **все шесть** таблиц от одного базового имени: очередь задач = `base`, сообщения = `base__msg$`, доставка = `base__log$`, типы = `base__type$`, offsets = `base__offset$`, ошибки = `base__error$`. Бросает `ArgumentException` на null/whitespace |
| `UseBaseTableName(string schemaName, string baseTableName)` | То же, плюс устанавливает `DatabaseSchemaName = schemaName`. Бросает `ArgumentException` на null/whitespace схемы |
| `WithSchema(string schemaName)` | Устанавливает только `DatabaseSchemaName`. Бросает `ArgumentNullException` на null/whitespace |
| `WithMsgTableName(string tableName)` | Переименовывает только таблицу сообщений |
| `WithDeliveryTableName(string tableName)` | Переименовывает только таблицу доставки |
| `WithTypeTableName(string tableName)` | Переименовывает только таблицу типов |
| `WithOffsetTableName(string tableName)` | Переименовывает только таблицу offsets |
| `WithErrorTableName(string tableName)` | Переименовывает только таблицу ошибок |

Все перегрузки `With*TableName` бросают `ArgumentNullException` на null/whitespace. Обратите внимание: fluent-метода для переименования **только** очереди задач нет — используйте `UseBaseTableName(...)` (устанавливает имя очереди = базовое имя) либо задайте свойство `TaskQueue.TableName` напрямую.

### Пример

```csharp
settings.TableSettings
    .UseBaseTableName("outbox")        // outbox, outbox__msg$, outbox__log$, outbox__type$, outbox__offset$, outbox__error$
    .WithSchema("my_outbox");

// fill factor по таблицам
settings.TableSettings.TaskQueue.FillFactor = 65;   // read-write — оставляем свободное место под обновления
settings.TableSettings.Message.FillFactor = 100;    // append-only

// переименование отдельных колонок
settings.TableSettings.Message.Fields =
{
    MsgId = "id",
    MsgPayload = "payload_bytes"
};
```

---

## PgOutboxMigrationSettings

Управляет job-ом создания партиций (дневные партиции создаются для timestamp-колонок, отсортированных по времени).

| Свойство | Тип | По умолчанию | Описание |
|---|---|---|---|
| `AsBackgroundJob` | `bool` | `true` | `true` — job миграции расписан: стартует сразу при запуске host'а, затем повторяется каждые `ExecutionInterval`. `false` — job зарегистрирован, но `Disabled()`; `IMigrationService` по-прежнему резолвится, так что миграцию можно запустить вручную (например, `WaitMigrationAsync(...)`) |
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

---

## PgOutboxCleanupSettings

Управляет job-ом дропа партиций: дневные партиции старше окна retention дропаются из всех таблиц outbox.

| Свойство | Тип | По умолчанию | Описание |
|---|---|---|---|
| `AsBackgroundJob` | `bool` | `true` | `true` — cleanup job работает по расписанию. `false` — job `Disabled()`; `IPartCleanupService` по-прежнему резолвится для ручного запуска |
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

---

## PgOutboxConsumeSettings

**Минимальные offsets** по группам консьюмеров — нижняя граница сохранённого offset группы (public, sealed). Публичный API не изменился (UUID v7 / `DateTimeOffset`), но курсор теперь это `msg_seq` (BIGINT), поэтому каждое значение «пола» транслируется при первом использовании:

- сырой floor (`Guid` v7 или `DateTimeOffset`) хранится в `Dictionary<string, ...>` с ключом id группы консьюмеров;
- при первой загрузке внутри транзакции с advisory-локом лоадер разрешает его в **эксклюзивную границу `msg_seq`** — `MAX(msg_seq)` сообщений, которые всё ещё сортируются ниже пола (0, если таких нет) — и кэширует результат на пару (группа, тенант), так что перевод стоимости платится один раз. Запросы разрешения фильтруют по `tenant_id`, поэтому граница своя у каждого тенанта: кэш только по группе отдавал границу первого тенанта всем остальным.

| Член | Описание |
|---|---|
| `WithMinOffset(string consumerGroupId, Guid offset)` | Задаёт пол для группы (upsert — повторный вызов для той же группы заменяет значение). Ожидает реальный UUID v7; разрешается как «пропустить все сообщения, чей `msg_id` сортируется ниже этого id» |
| `WithMinOffset(string consumerGroupId, DateTimeOffset offset)` | Задаёт пол по дате-времени; разрешается как «пропустить все сообщения, чей `msg_created_at` раньше этого момента» (точность — секунды: timestamp хранится как unix-секунды) |

Прежний геттер `GetMinOffset` удалён — он отдавал курсор в виде UUID v7 до C2 и теряет смысл, как только пол разрешается в `msg_seq`.

### Где применяется — `OutboxTaskLoader`

Для каждой пары «группа консьюмеров + тенант» loader:

1. берёт advisory-лок на группу,
2. читает сохранённый курсор из таблицы `__offset$` (`SELECT group_offset_seq WHERE consumer_group = ... AND tenant_id = ...`); если строки ещё нет, вставляет её, инициализируя разрешённым полом (`0`, если пол не задан),
3. разрешает (при первом использовании за запуск) и кэширует заданный пол в его эксклюзивную границу `msg_seq` — на пару (группа, тенант); см. выше,
4. вычисляет эффективный offset как `max(сохранённый offset, пол)` — пол двигает консьюмера только вперёд, никогда ниже заданной границы,
5. загружает батч через `... WHERE msg_seq > @offset ... ORDER BY msg_seq LIMIT n` — `msg_seq` назначается базой в момент COPY, поэтому откаченные/скошенные часы приложения не могут заставить новое сообщение сортироваться ниже уже продвинутого курсора,
6. сдвигает сохранённый курсор на максимум `msg_seq` загруженного батча (возвращается загрузкой).

Практический эффект: после утери offset, передеплоя или первого старта группы `WithMinOffset(group, DateTimeOffset.UtcNow)` заставит консьюмера начать «с сейчас», а не пережевывать всю историческую очередь. Обратите внимание: пол вычисляется по `msg_created_at`, как он записан в базе, — сообщения с временем публикации старее пола намеренно пропускаются, даже если пришли с опозданием.

### Пример

```csharp
settings.ConsumeSettings
    .WithMinOffset("cg_order_consumer", DateTimeOffset.UtcNow)  // пропустить всё, что опубликовано раньше
    .WithMinOffset("cg_analytics", Guid.Parse("01913a2e-8f3c-7a1e-8f3c-0a2b3c4d5e6f"));
```

---

## PgOutboxDeliveryOptions

Настройки доставки per-consumer-group, биндятся из одной секции `IConfiguration` — секция адресуется через `configurationKey`, переданный в `AddDelivery(..., configurationKey: ...)` / `AddDeliveryScoped(..., configurationKey: ...)`. Public, sealed.

### Приоритеты

Финальные `OutboxConsumerSettings` группы складываются из четырёх слоёв, от низшего к высшему:

```
OutboxDefaults  →  PgPollingSettings (только при WithPolling*)  →  секция группы  →  callback configure
```

**Какая именно секция.** По умолчанию действует конвенция: секция группы — `Outbox:DeliveryGroups:{groupId}` (префикс меняется `IOutboxBuilder.WithDeliveryConfigurationSection`, `null` выключает конвенцию). Явный `configurationKey` в `AddDelivery` побеждает конвенцию, а явная пустая строка `configurationKey: ""` отключает чтение секции для этой группы. Отсутствующая секция — no-op.

- **`PgPollingSettings`** применяются первыми и только к тем свойствам, которые они задают (`Interval`, `IdleMaxInterval`, `InitialDelay`, `MaxProcessingIterations` и, если включено явно, `BatchingWindow` / `PerTenantMaxDegreeOfParallelism`). Без `WithPolling*` слоя нет вовсе.
- **Частично заполненная** секция переопределяет только названные в ней свойства; остальные свойства сохраняют то, что билдер уже несёт (`OutboxDefaults`, значения из `PgPollingSettings` или более раннее переопределение).
- Группа **без** `configurationKey` читает конвенционную секцию `Outbox:DeliveryGroups:{groupId}` (если она существует) и настраивается `OutboxDefaults` + `PgPollingSettings` + `configure`; секции под другими префиксами не читаются.
- **Отсутствующая** или **существующая, но пустая** секция — no-op (все свойства биндятся в null → ничего не применяется).

### Свойства, которые можно задать

Все 16 скаляров `OutboxConsumerSettings` биндируемы и **nullable** — `null` означает «не задано, оставить как есть»:

| Свойство | Тип | Примечание |
|---|---|---|
| `Interval` | `TimeSpan?` | Период запуска job'а |
| `InitialDelay` | `TimeSpan?` | Задержка перед первым запуском после старта |
| `ConcurrencyLimit` | `int?` | Предел конкурентности расписания группы |
| `MaxConcurrency` | `int?` | Макс. одновременно работающих job'ов в группе |
| `RetryCountOnError` | `int?` | Повторы job'а при ошибке (`WithInfiniteRetries()` = `int.MaxValue`; отрицательные значения отклоняются) |
| `MaxBatchSize` | `int?` | Верхняя граница арендуемого батча |
| `MaxProcessingIterations` | `int?` | Итераций за цикл (`-1` = до опустошения) |
| `IterationDelay` | `TimeSpan?` | Задержка между итерациями в цикле |
| `LockDuration` | `TimeSpan?` | TTL блокировки арендуемой задачи |
| `LockRenewal` | `TimeSpan?` | Период продления блокировки |
| `LookbackInterval` | `TimeSpan?` | Насколько далеко назад искать необработанные |
| `MaxDeliveryAttempts` | `int?` | Бюджет попыток доставки перед dead-lettering |
| `BatchingWindow` | `TimeSpan?` | Окно накопления сообщений в батч |
| `PerTenantTimeout` | `TimeSpan?` | Таймаут обработки одного тенанта (`0` = нет) |
| `PerTenantMaxDegreeOfParallelism` | `int?` | Параллельность по тенантам (`1` = последовательно, `-1` = по ядру) |
| `IdleMaxInterval` | `TimeSpan?` | Верхняя граница адаптивного backoff-а пустой очереди (`0` = выключен) |

Значения `TimeSpan` биндятся из стандартного формата `HH:mm:ss` (`00:00:30`); `int` — из обычного целого.

### Намеренно исключены

Два члена `OutboxConsumerSettings` **не** биндируются — и намеренно:

- **`Paused`** — runtime-состояние, управляется через `IOutboxConsumerManager.Pause` / `Resume`, а не через конфигурацию.
- **`AsSingleton`** — lifetime-контракт регистрации: `AddDelivery` регистрирует keyed *singleton*-консьюмер, `AddDeliveryScoped` — keyed *scoped*-консьюмер. Оно фиксируется тем, какой метод вы вызываете; идентность группы, соответственно, привязана к явному аргументу `consumerGroupId`.

### Как применяется

`PgOutboxDeliveryOptionsProvider` — реализация `IDeliveryGroupOptionsProvider`, которую регистрирует этот пакет (заменяя базовый no-op) — резолвит `IConfiguration` и `PgPollingSettings` один раз при конструировании (оба опциональны: нет `IConfiguration` или не вызван `WithPolling*` — соответствующий слой просто отсутствует), затем на группу:

1. `PgPollingSettings.ApplyTo(builder)` — провайдерские дефолты опроса (только при `Enabled`); применяются **до** секции, поэтому секция и callback их перекрывают.
2. `PgOutboxDeliveryOptions.FromConfiguration(configuration, configurationKey)` — возвращает `null`, когда ключ пуст или секция отсутствует; иначе биндит секцию через source-generated `IConfigurationSection.Bind` (AOT-safe, тот же выбор, что у partitional PostgreSql-настроек).
3. `PgOutboxDeliveryOptions.ApplyTo(builder)` — применяет все non-null свойства к билдеру настроек, null-свойства не трогает; `IdleMaxInterval == 0` маппится в `WithFixedInterval()`, положительное значение — в `WithIdleBackoff(...)`.

Провайдер опрашивается только в **stage-2 (startup)** сборке настроек — stage-1 snapshot времени регистрации регистрируется раньше (он не видит секцию, т.к. `IConfiguration` нужен live-провайдер).

### Пример

```jsonc
// appsettings.json
{
  "DeliveryGroups": {
    "cg_order_consumer": {
      "MaxBatchSize": 64,
      "Interval": "00:00:30",
      "IdleMaxInterval": "00:00:30",
      "MaxDeliveryAttempts": 5
    }
  }
}
```

```csharp
services.AddSaOutbox(builder => builder
    .WithDeliveries(b => b
        .AddDelivery<OrderConsumer, OrderCreated>(
            "cg_order_consumer",
            (_, settings) => settings.StartImmediately(),   // последнее слово поверх секции
            configurationKey: "DeliveryGroups:cg_order_consumer")));
```

Здесь `MaxBatchSize` / `Interval` / `IdleMaxInterval` / `MaxDeliveryAttempts` берутся из секции (поверх `OutboxDefaults`), а `StartImmediately()` из callback'а — последнее слово по `InitialDelay`.

---

## PgPollingSettings

Провайдерские **дефолты опроса** для всех consumer-групп, которые их не переопределяют. Регистрируются методами `WithPolling` / `WithPollingProfile` / `WithPollingBudget` (см. `IPgOutboxConfiguration`); без такого вызова сервис `PgPollingSettings` в контейнере отсутствует и провайдер работает как раньше.

Реактивности здесь нет: это чистая настройка периодического опроса. Худший случай для простаивающей группы считается как

```
BatchingWindow + IdleMaxInterval + время дренажа
```

поэтому бюджет задержки разбивается с запасом: `BatchingWindow (3 с) + reserve + IdleMaxInterval`, где `reserve = max(5 с, 20% бюджета)`.

### Готовые профили (`WithPollingProfile`)

| Профиль | `Interval` | `IdleMaxInterval` | `InitialDelay` | `MaxProcessingIterations` | Худший случай |
|---|---|---|---|---|---|
| `Quiet` | 30 с | 45 с | 5 с | −1 | ~48 с |
| `Balanced` (по умолчанию) | 10 с | 30 с | 5 с | −1 | ~33 с |
| `Responsive` | 3 с | 15 с | 3 с | −1 | ~18 с |

### Бюджетирование (`WithPollingBudget`)

Бюджет — это верхняя граница времени «опубликовали → начали обрабатывать» для **простаивающей** группы. Он раскладывается на три части:

```
бюджет   = BatchingWindow (3 с) + reserve + IdleMaxInterval
reserve  = max(5 с, 20% бюджета)          // запас на дренаж, много тенантов и джиттер backoff-а
Interval = max(1 с, IdleMaxInterval / 3)  // пока есть работа — опрос втрое чаще
```

| Бюджет | `Interval` | `IdleMaxInterval` | `InitialDelay` | Худший случай |
|---|---|---|---|---|
| 30 с | 7 с | 21 с | 5 с | ~24 с |
| 60 с | 15 с | 45 с | 5 с | ~48 с |
| 120 с | 31 с | 93 с | 5 с | ~96 с |

`MaxProcessingIterations` всегда становится `-1`: всплеск дренируется в том же цикле, а не ждёт следующего тика. Бюджет меньше `BatchingWindow + reserve` (то есть ≤ 8 с при окне по умолчанию) отклоняется на этапе валидации. Сам `BatchingWindow` бюджет не меняет — окно остаётся тем, что задано в группе или в `OutboxDefaults`.

#### Пример: бюджет 1 минута и одно исключение

```csharp
services
    .AddSaOutbox(b => b.WithDeliveries(d => d
        .AddDelivery<OrderConsumer, OrderCreated>("orders")            // дефолты бюджета
        .AddDelivery<AuditConsumer, AuditEvent>("audit", (_, cs) => cs // исключение: SLA важнее
            .WithInterval(TimeSpan.FromSeconds(2))
            .WithFixedInterval())))
    .AddSaOutboxUsingPostgreSql(cfg => cfg
        .WithDataSource(...)
        .WithPollingBudget(TimeSpan.FromMinutes(1)));
```

Итоговые настройки групп — секция конфигурации и callback применяются после бюджета и перекрывают его:

| Группа | `Interval` | `IdleMaxInterval` | `InitialDelay` | `MaxProcessingIterations` | Источник |
|---|---|---|---|---|---|
| `orders` | 15 с | 45 с | 5 с | −1 | `WithPollingBudget(1 мин)` |
| `audit` | 2 с | 0 (фиксированный) | 5 с | −1 | callback перекрыл `Interval` и `IdleMaxInterval` |

Тот же результат для `audit` можно задать и конфигурацией, без callback'а:

```jsonc
{
  "DeliveryGroups": {
    "audit": { "Interval": "00:00:02", "IdleMaxInterval": "00:00:00" }
  }
}
```

> Бюджет — это **дефолт, а не жёсткий предел**: если группа переопределила `Interval` / `IdleMaxInterval`, её худший случай считается по её значениям.

### Ручная настройка (`WithPolling`)

```csharp
.WithPolling((_, polling) => polling
    .UseProfile(PgPollingProfile.Balanced)
    .WithPerTenantParallelism(4)                      // много тенантов у одной группы
    .WithBatchingWindow(TimeSpan.FromSeconds(1)))     // осознанно: влияет и на ретраи Warn
```

### Что намеренно не трогается

- `BatchingWindow` — `null` по умолчанию: окно служит ещё и паузой для `Warn` без явной postpone, поэтому менять его «заодно» нельзя.
- `LockDuration` / `LockRenewal` / `LookbackInterval` / `MaxBatchSize` / `MaxDeliveryAttempts` — решения уровня группы, у них свои дефолты.
- `PerTenantMaxDegreeOfParallelism` — задаётся только явно (`WithPerTenantParallelism`).
- `Paused` / `AsSingleton` — не настройки опроса (см. `PgOutboxDeliveryOptions`).

Все значения валидируются при первом резолве `PgPollingSettings`: `Interval > 0`, `IdleMaxInterval ≥ Interval` (когда включён), `InitialDelay ≥ 0`, `MaxProcessingIterations ≥ -1`.

---

## OutboxFieldDefaults

Static-класс с именами колонок по умолчанию, которые используются каждым свойством `Fields`. Сгруппировано по таблицам, к которым они принадлежат:

| Группа | Константа | Значение по умолчанию |
|---|---|---|
| Общие (сообщение) | `MsgId` | `msg_id` |
| Общие (сообщение) | `TenantId` | `tenant_id` |
| Общие (сообщение) | `MsgPart` | `msg_part` |
| Общие (сообщение) | `MsgPayloadId` | `msg_payload_id` |
| Общие (сообщение) | `MsgPayloadType` | `msg_payload_type` |
| Общие (сообщение) | `MsgPayload` | `msg_payload` |
| Общие (сообщение) | `MsgPayloadSize` | `msg_payload_size` |
| Общие (сообщение) | `MsgSeq` | `msg_seq` |
| Общие (сообщение) | `MsgTraceId` | `msg_trace_id` |
| Общие (сообщение) | `MsgCreatedAt` | `msg_created_at` |
| TaskQueue (`outbox`) | `TaskId` | `task_id` |
| TaskQueue (`outbox`) | `ConsumerGroup` | `consumer_group` |
| TaskQueue (`outbox`) | `TaskLockExpiresOn` | `task_lock_expires_on` |
| TaskQueue (`outbox`) | `TaskTransactId` | `task_transact_id` |
| TaskQueue (`outbox`) | `MsgSeq` | `msg_seq` |
| TaskQueue (`outbox`) | `TaskCreatedAt` | `task_created_at` |
| Delivery (`__log$`) | `DeliveryId` | `delivery_id` |
| Delivery (`__log$`) | `DeliveryAttempt` | `delivery_attempt` |
| Delivery (`__log$`) | `DeliveryStatusCode` | `delivery_status_code` |
| Delivery (`__log$`) | `DeliveryStatusMessage` | `delivery_status_message` |
| Delivery (`__log$`) | `DeliveryCreatedAt` | `delivery_created_at` |
| Error (`__error$`) | `ErrorId` | `error_id` |
| Error (`__error$`) | `ErrorType` | `error_type` |
| Error (`__error$`) | `ErrorMessage` | `error_message` |
| Error (`__error$`) | `ErrorCreatedAt` | `error_created_at` |
| Type (`__type$`) | `TypeId` | `type_id` |
| Type (`__type$`) | `TypeName` | `type_name` |
| Offset (`__offset$`) | `GroupOffset` | `group_offset` |
| Offset (`__offset$`) | `GroupOffsetSeq` | `group_offset_seq` |
| Offset (`__offset$`) | `GroupUpdatedAt` | `group_updated_at` |

Константы «Общие (сообщение)» разделяют несколько таблиц (одна и та же колонка `msg_id` есть в таблицах сообщений, очереди задач и доставки); `MsgSeq` есть и в таблице сообщений, и в таблице очереди задач; `ConsumerGroup`, `TenantId`, `TaskId`, `TaskLockExpiresOn`, `TaskTransactId`, `TaskCreatedAt` и `ErrorId` разделяются между таблицами очереди задач / доставки / offsets, как показано выше.

---

## Сериализация

Сериализация живёт в ядре (`Sa.Outbox.Serialization`) и общая для всех провайдеров:

- `IOutboxMessageSerializer` — контракт (`Serialize<T>(Stream, T)` / `Deserialize<T>(Stream)`).
- `JsonOutboxMessageSerializer` — дефолт: UTF-8 JSON на рефлексии (AOT-предупреждения `IL2026`/`IL3050`
  подавлены), регистрируется `AddSaOutbox` через `TryAddSingleton`.
- `OutboxPayloadCodec` — мост в байты через пул-стрим для провайдеров, хранящих payload массивом
  (путь `COPY` в PostgreSQL его не использует — он пишет поток напрямую).

Этот провайдер резолвит core-сервис и своего сериализатора не имеет. Интерфейс
`Sa.Outbox.PostgreSql.Serialization.IOutboxMessageSerializer` — совместимый подтип core-интерфейса:
существующая реализация компилируется и проходит `WithMessageSerializer(...)`, а прямая регистрация
в DI под ним мостится на core-сервис.

Когда менять дефолт: (a) публикация в **Native AOT** и нужен source-generated JSON
(`[JsonSourceGenerationOptions]` + `JsonSerializerContext`) вместо рефлексии; (b) нужен не-JSON
wire-формат (ProtoBuf, MessagePack); (c) нужны кастомные опции (naming policy, полиморфизм,
конвертеры). Используйте любую из трёх перегрузок `WithMessageSerializer(...)` — см. секцию
`IPgOutboxConfiguration` — либо настройте сериализатор один раз на уровне ядра, где он покрывает
все провайдеры.

---

## Примеры использования

### 1. Кастомная схема, базовое имя таблиц и retention

```csharp
services.AddSaOutboxUsingPostgreSql(cfg => cfg
    .WithDataSource(ds => ds
        .Options(ob => ob.Configure(o => o.ConnectionString =
            "Host=localhost;Database=outbox_db;Username=postgres;Password=postgres")))
    .WithOutboxSettings((_, settings) =>
    {
        // схема + все шесть имён таблиц одним вызовом
        settings.TableSettings
            .UseBaseTableName("outbox")
            .WithSchema("my_outbox");

        // fill factor
        settings.TableSettings.TaskQueue.FillFactor = 65;
        settings.TableSettings.Message.FillFactor = 100;

        // обслуживание партиций
        settings.MigrationSettings
            .RunAsJob()
            .WithExecutionInterval(TimeSpan.FromHours(6));
        settings.MigrationSettings.ForwardDays = 3;

        settings.CleanupSettings
            .RunAsJob()
            .WithRetentionDays(30);
        settings.CleanupSettings.ExecutionInterval = TimeSpan.FromHours(4);
    })
);
```

### 2. Отключение background-миграции

```csharp
services.AddSaOutboxUsingPostgreSql(cfg => cfg
    .WithDataSource(ds => ds.Options(ob => ob.Configure(o => o.ConnectionString = "Host=localhost;Database=outbox_db;Username=postgres;Password=postgres")))
    .WithOutboxSettings((_, settings) =>
    {
        settings.MigrationSettings.AsBackgroundJob = false;  // job будет Disabled()
        // IMigrationService по-прежнему резолвится — миграцию можно запускать вручную:
        // var migration = host.Services.GetRequiredKeyedService<IMigrationService>(OutboxScope.DefaultKey);
        // await migration.WaitMigrationAsync(TimeSpan.FromSeconds(30), ct);
    })
);
```

### 3. Минимальный offset + кастомный сериализатор

```csharp
// ваш сериализатор: stateless, parameterless-конструктор
public sealed class OrderMessageSerializer : IOutboxMessageSerializer
{
    public T? Deserialize<T>(Stream stream) => JsonSerializer.Deserialize<T>(stream);
    public void Serialize<T>(Stream stream, T value) => JsonSerializer.Serialize(stream, value);
}

services.AddSaOutboxUsingPostgreSql(cfg => cfg
    .WithDataSource(ds => ds.Options(ob => ob.Configure(o => o.ConnectionString = "Host=localhost;Database=outbox_db;Username=postgres;Password=postgres")))
    .WithOutboxSettings((_, settings) =>
    {
        // новая группа консьюмеров стартует «с сейчас» — без пережёвывания исторической очереди
        settings.ConsumeSettings
            .WithMinOffset("cg_order_consumer", DateTimeOffset.UtcNow)
            .WithMinOffset("cg_analytics", new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
    })
    // убирает дефолтный JSON-сериализатор и регистрирует ваш
    .WithMessageSerializer<OrderMessageSerializer>()
);
```

---

Полный quick start — см. readme пакета: [`../Readme-ru.md`](../Readme-ru.md).
