# Размер пакета, аренда и повторы

[← Конфигурация](Readme-ru.md) · [English](Delivery.md)

PostgreSQL по умолчанию выдаёт до **1024 сообщений** за ручное чтение или вызов фонового батчевого обработчика. У одиночных обработчиков по умолчанию одно сообщение. Размер пакета публикации настраивается отдельно.

ACK выполняет одну команду завершения на весь непустой батч, в том числе для 4096 и 8192 сообщений. Массивы параметров растут вместе с размером батча и содержат только метаданные доставки. Запись ошибок и подготовка партиций выполняются отдельными командами.

Лимит можно задать через `MaxBatchSize` в секции группы или `WithMaxBatchSize(n)` в коде. Параметр `batchSize` в `ReadAsync` меняет лимит на один вызов. Для крупных сообщений, медленной обработки или множества параллельных тенантов стоит уменьшить лимит.

## PgOutboxConsumeSettings

`WithMinOffset` задаёт для группы минимальную дату. При первой загрузке Outbox вычисляет начальную границу только по сообщениям этого тенанта и раздела (`part`). Другой раздел может зафиксировать сообщение с большим номером раньше и не должен сдвигать этот курсор.

Граница равна `MIN(msg_seq) - 1` среди подходящих сообщений. Если таких сообщений нет, берётся максимальный номер в том же разделе этого тенанта или 0 для пустого раздела. Загрузчик кэширует результат по группе, тенанту и разделу. При каждой загрузке он также проверяет саму дату.

| Член | Описание |
|---|---|
| `WithMinOffset(string consumerGroupId, DateTimeOffset offset)` | Пропускает сообщения с `msg_created_at` раньше заданного момента. Точность — одна секунда |

Используется последняя заданная дата. При переходе с перегрузки для UUID укажите время публикации явно. Порядок UUID может отличаться от порядка публикации.

### Как работает курсор

1. `OutboxTaskLoader` берёт транзакционную блокировку для группы и тенанта и читает курсор из `__offset$`.
2. Если курсора нет, загрузчик создаёт его с вычисленной границей или с нулём, когда `WithMinOffset` не задан.
3. Загрузчик выбирает сообщения с `msg_seq` больше максимума из сохранённого курсора и границы, проверяет дату и сортирует по `msg_seq`.
4. После загрузки пачки курсор сдвигается до максимального `msg_seq` в пачке.

`WithMinOffset(group, DateTimeOffset.UtcNow)` позволяет новой группе пропустить историю. Сообщения с более ранним временем публикации пропускаются, даже если пришли позже. Изменение границы не отматывает уже сохранённый курсор.

### Пример

```csharp
settings.ConsumeSettings
    .WithMinOffset("cg_order_consumer", DateTimeOffset.UtcNow)  // пропустить всё, что опубликовано раньше
    .WithMinOffset("cg_analytics", new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
```

## PgOutboxDeliveryOptions

Настройки доставки per-consumer-group, биндятся из одной секции `IConfiguration` — секция адресуется через `configurationKey`, переданный в `AddBatchConsumerSingleton(..., configurationKey: ...)` / `AddBatchConsumer(..., configurationKey: ...)`. Public, sealed.

### Приоритеты

Финальные `OutboxConsumerSettings` группы складываются из четырёх слоёв, от низшего к высшему:

```
OutboxDefaults  →  PostgreSQL MaxBatchSize  →  PgPollingSettings (только при WithPolling*)  →  секция группы  →  callback configure
```

**Какая именно секция.** По умолчанию действует конвенция: секция группы — `Outbox:DeliveryGroups:{groupId}` (префикс меняется `IOutboxBuilder.WithDeliveryConfigurationSection`, `null` выключает конвенцию). Явный `configurationKey` в `AddBatchConsumerSingleton` побеждает конвенцию, а явная пустая строка `configurationKey: ""` отключает чтение секции для этой группы. Отсутствующая секция — no-op.

- **`PgPollingSettings`** применяются первыми и только к тем свойствам, которые они задают (`Interval`, `IdleMaxInterval`, `InitialDelay`, `MaxProcessingIterations` и, если включено явно, `BatchingWindow` / `PerTenantMaxDegreeOfParallelism`). Без `WithPolling*` слоя нет вовсе.
- **Частично заполненная** секция переопределяет только названные в ней свойства; остальные свойства сохраняют то, что билдер уже несёт (`OutboxDefaults`, значения из `PgPollingSettings` или более раннее переопределение).
- Группа **без** `configurationKey` читает конвенционную секцию `Outbox:DeliveryGroups:{groupId}` (если она существует) и настраивается `OutboxDefaults` + `PgPollingSettings` + `configure`; секции под другими префиксами не читаются.
- **Отсутствующая** или **существующая, но пустая** секция — no-op (все свойства биндятся в null → ничего не применяется).

### Свойства, которые можно задать

Все 15 скаляров `OutboxConsumerSettings` биндируемы и **nullable** — `null` означает «не задано, оставить как есть»:

| Свойство | Тип | Примечание |
|---|---|---|
| `Interval` | `TimeSpan?` | Период запуска job'а |
| `InitialDelay` | `TimeSpan?` | Задержка перед первым запуском после старта |
| `ConcurrencyLimit` | `int?` | Предел конкурентности расписания группы |
| `MaxConcurrency` | `int?` | Макс. одновременно работающих job'ов в группе |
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
- **`AsSingleton`** — lifetime-контракт регистрации: `AddBatchConsumerSingleton` регистрирует keyed *singleton*-консьюмер, `AddBatchConsumer` — keyed *scoped*-консьюмер. Оно фиксируется тем, какой метод вы вызываете; идентность группы, соответственно, привязана к явному аргументу `consumerGroupId`.

### Как применяется

`PgOutboxDeliveryOptionsProvider` — реализация `IDeliveryGroupOptionsProvider`, которую регистрирует этот пакет (заменяя базовый no-op) — резолвит `IConfiguration` и `PgPollingSettings` один раз при конструировании (оба опциональны: нет `IConfiguration` или не вызван `WithPolling*` — соответствующий слой просто отсутствует), затем на группу:

1. `PgPollingSettings.ApplyTo(builder)` — провайдерские дефолты опроса (только при `Enabled`); применяются **до** секции, поэтому секция и callback их перекрывают.
2. `PgOutboxDeliveryOptions.FromConfiguration(configuration, configurationKey)` — возвращает `null`, когда ключ пуст или секция отсутствует; иначе биндит секцию через source-generated `IConfigurationSection.Bind` (AOT-safe, тот же выбор, что у partitional PostgreSql-настроек).
3. `PgOutboxDeliveryOptions.ApplyTo(builder)` — применяет все non-null свойства к билдеру настроек, null-свойства не трогает; `IdleMaxInterval == 0` маппится в `WithFixedInterval()`, положительное значение — в `WithIdleBackoff(...)`.

При первом разрешении `IOutboxConsumerManager` менеджер применяет настройки провайдера и секции группы, затем один раз вызывает `configure` с корневым `IServiceProvider`.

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
        .AddBatchConsumerSingleton<OrderConsumer, OrderCreated>(
            "cg_order_consumer",
            (_, settings) => settings.StartImmediately(),   // последнее слово поверх секции
            configurationKey: "DeliveryGroups:cg_order_consumer")));
```

Здесь `MaxBatchSize` / `Interval` / `IdleMaxInterval` / `MaxDeliveryAttempts` берутся из секции (поверх `OutboxDefaults`), а `StartImmediately()` из callback'а — последнее слово по `InitialDelay`.
