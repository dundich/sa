# Настройка групп и частоты опроса

[← Пошаговая настройка](Readme-ru.md) · [English](Groups.md)

В одном провайдере PostgreSQL регистрируйте каждый ID группы только один раз.
У каждого тенанта один курсор на группу. Один тип сообщения можно доставлять нескольким
группам. Для разных CLR-типов с одинаковым коротким именем задайте разные `part`,
поскольку фильтр доставки не учитывает пространство имён. При конфликте маршрутов запуск
завершится ошибкой. Независимые провайдеры могут использовать одинаковые ID групп.

Перед записью провайдер сверяет CLR-тип сообщения с локально зарегистрированным
потребителем для той же пары `part` и короткого имени. При несовпадении обычная
публикация выбрасывает `ArgumentException`, а `PublishBatchDetailedAsync` возвращает
`Rejected`. Это действует и в транзакции вызывающего кода. Если потребитель запущен
только в другом процессе, согласуйте типы и `part` между приложениями.

Для зарегистрированных групп `RentDelivery<TMessage>` проверяет `part`, короткое имя
и CLR-тип до загрузки задач. При несовпадении вызов завершается с `ArgumentException`,
курсор остаётся на месте. Проверка распространяется и на `ProcessMessages<TMessage>`.
Для группы без локальной регистрации низкоуровневый API использует переданный фильтр.

## Настройки группы из конфигурации (`configurationKey`)

Явные перегрузки `AddBatchConsumerSingleton` / `AddBatchConsumer` с `consumerGroupId` принимают опциональный `configurationKey` — путь к секции `IConfiguration` с настройками этой группы (биндится в `PgOutboxDeliveryOptions`; см. [Configuration/Readme-ru.md](../Configuration/Delivery-ru.md#pgoutboxdeliveryoptions)):

```csharp
.AddBatchConsumer<OrderConsumer, OrderCreated>(
    "cg_order_consumer",
    (_, settings) => settings
        .StartImmediately()
        .WithMaxBatchSize(16),
    configurationKey: "DeliveryGroups:cg_order_consumer")
```

Настройки группы в порядке повышения приоритета

```
OutboxDefaults  →  PostgreSQL  →  секция конфигурации  →  callback configure
```

- **Какая секция** — по умолчанию конвенция `Outbox:DeliveryGroups:{groupId}`; явный `configurationKey` её перекрывает, а `configurationKey: ""` отключает чтение секции для этой группы. Префикс конвенции меняется `IOutboxBuilder.WithDeliveryConfigurationSection(...)`, `null` выключает её.
- **Ключ задан** — non-null значения секции вставляются между дефолтами и callback `configure`; частично заполненная секция переопределяет только то, что в ней названо.
- **Группа без ключа** читает конвенционную секцию, если она существует; секции под другими префиксами не читаются.
- Отсутствующая или пустая секция — no-op.
- `Paused` — runtime-состояние (`IOutboxConsumerManager`), `AsSingleton` фиксируется тем, какой метод вы вызываете, а identность группы привязана к явному аргументу `consumerGroupId` — ни одно из них не берётся из секции.

Достаточно, чтобы секция входила в `IConfiguration`, зарегистрированный в DI (например, appsettings.json при `Host.CreateDefaultBuilder`); провайдер читает её лениво при старте — изменение секции и рестарт и есть workflow конфигурации.

## Справочник настроек `OutboxConsumerSettingsBuilder`

Единый fluent-билдер для всех параметров consumer group:

| Метод | По умолчанию | Описание |
|---|---|---|
| `WithInterval(span)` | 1 мин | Период опроса |
| `StartImmediately()` | — | Старт без ожидания первого интервала |
| `WithMaxBatchSize(n)` | 1024 | Макс. сообщений за батч |
| `WithMaxDeliveryAttempts(n)` | 3 | Стоп-повторы после N попыток |
| `WithLockDuration(span)` | 30 с | TTL блокировки сообщения |
| `WithLockRenewal(span)` | 10 с | Период продления блокировки |
| `WithLookbackInterval(span)` | 7 дн | История поиска необработанных |
| `WithBatchingWindow(span)` | 3 с | Окно агрегации сообщений |
| `WithNoBatchingWindow()` | — | Взять всё доступное сейчас |
| `WithConcurrencyLimit(n)` | 1 | Одновременных задач |
| `WithMaxConcurrency(n)` | 48 | Макс. параллельных процессоров |
| `WithMaxProcessingIterations(n)` | 10 | Итераций за цикл (-1 = безлимитно) |
| `WithSingleIteration()` | — | Одна итерация (тестирование) |
| `WithUnlimitedIterations()` | — | Безлимитные итерации |
| `WithIterationDelay(span)` | 0 с | Задержка между итерациями |
| `WithPerTenantTimeout(span)` | 0 | Таймаут обработки одного тенанта |
| `WithPerTenantMaxDegreeOfParallelism(n)` | 1 | Параллельность по тенантам (1 = последовательно, -1 = все ядра) |
| `WithTenantSequentialProcessing()` | 1 | Последовательная обработка по тенантам |
| `WithTenantMaxParallelism()` | -1 | Максимальная параллельность по тенантам |
| `Paused(bool)` | false | Пауза consumer group |
| `Resumed()` | — | Снять с паузы |
| `AsSingleton(bool)` | true | Singleton (один на кластер) vs Scoped |

Ручные читатели и фоновые обработчики PostgreSQL по умолчанию получают аренду на 30 секунд и продлевают её каждые 10 секунд.
Если группа явно задаёт TTL до 10 секунд включительно и не задаёт период продления, сохраняется прежний интервал 3 секунды.
Для TTL до 3 секунд включительно задайте более короткий период явно. Период всегда должен быть меньше TTL.

## Бюджет латентности сразу для всех групп

Вместо повторения `Interval` / `IdleMaxInterval` / `InitialDelay` в каждом `AddBatchConsumerSingleton` их можно задать один раз на провайдере. Это дефолты — секция группы и её callback по-прежнему побеждают:

```csharp
services.AddSaOutboxUsingPostgreSql(cfg => cfg
    .WithDataSource(...)
    .WithPollingBudget(TimeSpan.FromMinutes(1)));   // простаивающая группа: ~48 с худший случай
// или один из: .WithPollingProfile(PgPollingProfile.Quiet / Balanced / Responsive)
```

`WithPollingBudget` делит бюджет как `BatchingWindow (3 с) + reserve (max(5 с, 20%)) + IdleMaxInterval` и ставит `MaxProcessingIterations = -1`, чтобы всплеск дренировался в том же цикле. Таблицы значений — в [`Configuration/Readme-ru.md` → `PgPollingSettings`](../Configuration/Polling-ru.md#pgpollingsettings). Без вызова этих методов не регистрируется ничего.

## Runtime-управление настройками

Настройки автоматически регистрируются в `IOutboxConsumerManager` при первом запуске job'а. Для runtime-изменений:

```csharp
var manager = host.Services.GetRequiredService<IOutboxConsumerManager>();

// Atomic swap — новый снимок применяется на следующей итерации
manager.Apply("cg_order_consumer", s => s with { MaxBatchSize = 64 });

// Pause / Resume
manager.Pause("cg_order_consumer");
manager.Unpause("cg_order_consumer");

// Подписка на изменения
using var sub = manager.Subscribe("cg_order_consumer", updated =>
{
    // реакция на изменение настроек
});

// Проверка состояния
bool paused = manager.IsPaused("cg_order_consumer");
```

> **Self-bootstrapping:** `DeliveryJob` автоматически регистрирует настройки в `IOutboxConsumerManager` при первом запуске. Используется `TryRegister` для безопасной конкурентной регистрации — если несколько инстансов приложения стартуют одновременно, только один успешно зарегистрирует настройки, остальные прочитают канонический снимок из менеджера.
