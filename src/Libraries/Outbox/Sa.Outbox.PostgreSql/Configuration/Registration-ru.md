# Подключение и привязка настроек

[← Конфигурация](Readme-ru.md) · [English](Registration.md)

## IPgOutboxConfiguration

Публичная fluent-поверхность, получаемая как аргумент `configure` у `AddSaOutboxUsingPostgreSql(...)`.

| Метод | Назначение |
|---|---|
| `WithMessageSerializer(Func<IServiceProvider, IOutboxMessageSerializer>)` | Заменить сериализатор фабрикой, резолвимой из DI |
| `WithMessageSerializer<TService>(TService instance)` | Заменить сериализатор заранее созданным инстансом |
| `WithMessageSerializer<TService>()` | Зарегистрировать тип сериализатора с зависимостями из DI |
| `WithOutboxSettings(Action<IServiceProvider, PgOutboxSettings>?)` | Зарегистрировать делегат, настраивающий `PgOutboxSettings` (таблицы / миграция / очистка / consume) |
| `WithOutboxSettingsFromConfiguration(string)` *(extension)* | Забиндить скалярную часть `PgOutboxSettings` из секции `IConfiguration` (см. `PgOutboxOptions`) |
| `WithPolling(Action<IServiceProvider, PgPollingSettings>?)` | Зарегистрировать дефолтный профиль опроса для всех групп (см. `PgPollingSettings`); без вызова сервис не регистрируется |
| `WithPollingBudget(TimeSpan)` / `WithPollingProfile(PgPollingProfile)` *(extensions)* | Задать тот же профиль из одного числа или пресета |
| `WithPollingFromConfiguration(string)` *(extension)* | Забиндить профиль опроса из секции `IConfiguration` (см. `PgPollingOptions`) |
| `WithDataSource(Action<IDataSourceBuilder>?)` | Настроить источник данных PostgreSQL (connection string): секция через `FromConfiguration`, конвейер опций через `Options(...)` |

Все методы возвращают тот же `IPgOutboxConfiguration` для цепочки.

### `WithMessageSerializer` — три перегрузки

Сериализатор PostgreSQL действует только для своего ключа, включая `OutboxScope.DefaultKey`. Если его нет, используется общий сериализатор ядра. По умолчанию это `JsonOutboxMessageSerializer`. Фабрика должна создавать новый экземпляр. Экземпляры, созданные фабрикой или контейнером по типу, освобождает DI. Переданный готовый экземпляр освобождает вызывающий код.

### `WithOutboxSettings`

Принимает опциональный `Action<IServiceProvider, PgOutboxSettings>`. Если делегат не null, он сохраняется как singleton и затем применяется внутри фабрики `PgOutboxSettings` (см. порядок регистрации). Параметр `IServiceProvider` доступен, если при настройке нужно почитать другие зарегистрированные сервисы (например, `IConfiguration`).

### `WithDataSource`

Принимает опциональный callback `Action<IDataSourceBuilder>` и делегирует его в `AddSaPostgreSqlDataSource(...)` из `Sa.Data.PostgreSql` — секция приходит через `FromConfiguration(...)`, конвейер опций — через `Options(...)`; полный конвейер (нормализация, валидация, `ValidateOnStart()`) описан в её [readme](../../../Data/Sa.Data.PostgreSql/Readme-ru.md). Единственная опция — `ConnectionString`; пулинг и прочие опции Npgsql настраиваются внутри самой строки (например, `Minimum Pool Size`, `Maximum Pool Size`, `Search Path`, `Timeout`). `Search Path` дополнительно управляет авто-наследованием схемы outbox-таблиц; пустая строка переиспользует `NpgsqlDataSource`, зарегистрированный в DI, вместо открытия второго pool'а.

### `WithPolling` и пресеты

Позволяет задать **дефолты опроса сразу для всех consumer-групп** провайдера, не переписывая `configure`-callback у каждого `AddBatchConsumerSingleton`. Значения — не override: секция группы и её callback применяются позже и побеждают.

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
