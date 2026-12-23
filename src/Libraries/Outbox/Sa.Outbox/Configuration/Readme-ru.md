# Конфигурация

[English](Readme.md)

[← Sa.Outbox](../Readme-ru.md)

Регистрация консьюмеров, настройки потребления и публикации, сериализация, мультитенантность и runtime-управление в ядре `Sa.Outbox`. Часть документации [`Sa.Outbox`](../Readme-ru.md); хранилище и доставку предоставляет провайдер — см. [Доступные провайдеры](../Providers-ru.md#доступные-провайдеры).

Начните с одной группы. Размер пакета влияет на пропускную способность, интервал опроса на задержку, а длительность аренды на работу с медленным обработчиком.

| Симптом | Что проверить сначала |
|---|---|
| Сообщения не доходят | Сравните tenant, тип сообщения и раздел у отправителя и обработчика. |
| Одно сообщение долго ждёт | Проверьте окно накопления `BatchingWindow`, прежде чем уменьшать интервал опроса. |
| Событие обрабатывается повторно | Проверьте вызов `Ok()` и продление аренды. Повторный запуск должен быть безопасен. |
| HTTP-запрос начинает новый трейс | Проверьте [Activity обработчика и подписку на события](Tracing-ru.md). |

## Регистрация консьюмеров

```csharp
builder.Services.AddSaOutbox(builder => builder
    .WithDeliveries(d => d
        // Singleton delivery (один инстанс на всё приложение)
        .AddDelivery<MyConsumer, MyMessage>("orders", (sp, cs) => {
            cs
                .WithMaxBatchSize(32)
                .WithLockDuration(TimeSpan.FromSeconds(10))
                .WithMaxDeliveryAttempts(5)
                .WithInterval(TimeSpan.FromSeconds(30))
                .WithInitialDelay(TimeSpan.FromSeconds(5));
        })
        // Scoped delivery (DI-scoped на каждую доставку)
        .AddDeliveryScoped<TenantAwareConsumer, EventData>("events")
    )
);
```

> **Self-bootstrapping:** `DeliveryJob` автоматически регистрирует настройки в `IOutboxConsumerManager` при первом выполнении. Отдельный сервис инициализации не нужен — каждое задание читает живые снимки из менеджера, включая runtime-изменения через `Apply()`.

Настройки группы можно брать и из `IConfiguration`, а не из кода: у `AddDelivery` /
`AddDeliveryScoped` есть необязательный `configurationKey`, а ядро по соглашению применяет секцию
`Outbox:DeliveryGroups:{group}` — префикс меняется (или отключается) через
`WithDeliveryConfigurationSection(...)`:

```csharp
builder.Services.AddSaOutbox(builder => builder
    .WithDeliveryConfigurationSection("Outbox:DeliveryGroups") // по умолчанию; null отключает соглашение
    .WithDeliveries(d => d.AddDeliveryScoped<OrderConsumer, OrderPlaced>("orders"))
);
```

Само соглашение реализовано в ядре, а биндинг секции — в пакете-провайдере: правила для PostgreSQL
(nullable-свойства, приоритеты, что намеренно исключено) — в
[`../../Sa.Outbox.PostgreSql/Configuration/Delivery-ru.md`](../../Sa.Outbox.PostgreSql/Configuration/Delivery-ru.md#pgoutboxdeliveryoptions).

## Настройки потребления

`OutboxConsumerSettings` — единый immutable record. Все параметры задаются через `OutboxConsumerSettingsBuilder`:

> **Примечание о миграции (0.22 → следующая версия):** настройка повторов job'а при ошибке удалена вместе с `IfErrorRetry` из `Sa.Schedule`. `RetryCountOnError` (в `OutboxConsumerSettings`, `OutboxDefaults` и `PgOutboxDeliveryOptions`), `WithRetryCountOnError`, `WithNoRetries` и `WithInfiniteRetries` больше не существуют. Старый ключ конфигурации игнорируется; необработанная ошибка job'а доставки теперь закрывает приложение при первом же сбое. Повторы на уровне сообщений (`MaxDeliveryAttempts`, courier backoff, `Retry`/`Warn`) не затронуты.

| Параметр | По умолчанию | Описание |
|----------|-------------|---------|
| `ConsumerGroupId` | — | Уникальный идентификатор группы |
| `AsSingleton` | true | Singleton (один на кластер) vs Scoped |
| `Interval` | 1 мин | Период выполнения между итерациями |
| `InitialDelay` | 10 сек | Задержка перед первым выполнением |
| `ConcurrencyLimit` | 1 | Количество параллельных воркеров |
| `MaxConcurrency` | 48 | Абсолютный потолок процессоров |
| `IterationDelay` | 0 сек | Задержка между итерациями в цикле |
| `MaxProcessingIterations` | 10 | Итераций за цикл (-1 = бесконечно) |
| `LockDuration` | 10 сек | TTL блокировки записи |
| `LockRenewal` | 3 сек | Интервал продления блокировки |
| `LookbackInterval` | 7 дней | Окно поиска истории необработанных сообщений |
| `MaxDeliveryAttempts` | 3 | Макс. попыток доставки перед DLQ |
| `MaxBatchSize` | 128 | Макс. сообщений в батче |
| `BatchingWindow` | 3 сек | Окно агрегации сообщений |
| `PerTenantTimeout` | 0 | Таймаут на обработку одного арендатора |
| `PerTenantMaxDegreeOfParallelism` | 1 | Параллелизм по арендаторам (1 = последовательно, -1 = все ядра) |
| `Paused` | false | Флаг паузы |
| `IdleMaxInterval` | 0 (выключено) | Верхняя граница адаптивного backoff-а пустой очереди; при установке должен быть `>= Interval` |

**`ConsumerGroupId` — это идентичность, а не метка.** `AddDelivery` / `AddDeliveryScoped` используют
его без изменений как ключ DI потребителя, ключ настроек, имя job и часть имени партиции
PostgreSQL. Допустимы только строчные ASCII-буквы, цифры и `_`; `es-group`, `ES_GROUP` и подобные
бросают `ArgumentException` вместо тихого преобразования в `es_group`, поэтому две регистрации не
могут схлопнуться в одну группу.

То же правило действует для имени, которое выводит `IConsumerGroupNamingStrategy` (перегрузки
`AddDelivery` без id): стратегия, возвращающая `Orders-V2`, тоже падает на регистрации, а не
превращается в `orders_v2`. В тексте ошибки источник — стратегия — назван явно.

## Оглавление

- [Опрос очереди и настройка работающей группы](Polling-ru.md)
- [Публикация и сериализация](Publishing-ru.md)
- [Тенанты и типы сообщений](Routing-ru.md)
- [Передача TraceId через HTTP и Outbox](Tracing-ru.md)
