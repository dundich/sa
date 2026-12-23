# Размер пакета, аренда и повторы

[← Конфигурация](Readme-ru.md) · [English](Delivery.md)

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

## PgOutboxDeliveryOptions

Настройки доставки per-consumer-group, биндятся из одной секции `IConfiguration` — секция адресуется через `configurationKey`, переданный в `AddBatchConsumerSingleton(..., configurationKey: ...)` / `AddBatchConsumer(..., configurationKey: ...)`. Public, sealed.

### Приоритеты

Финальные `OutboxConsumerSettings` группы складываются из четырёх слоёв, от низшего к высшему:

```
OutboxDefaults  →  PgPollingSettings (только при WithPolling*)  →  секция группы  →  callback configure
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
