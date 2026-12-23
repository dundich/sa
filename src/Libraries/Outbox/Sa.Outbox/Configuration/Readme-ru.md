# Конфигурация

**Русский** | [English](Readme.md)

Регистрация консьюмеров, настройки потребления и публикации, сериализация, мультитенантность и runtime-управление в ядре `Sa.Outbox`. Часть документации [`Sa.Outbox`](../Readme-ru.md); хранилище и доставку предоставляет провайдер — см. [Доступные провайдеры](../Readme-ru.md#доступные-провайдеры).

## Содержание

- [Регистрация консьюмеров](#регистрация-консьюмеров)
- [Управление настройками во время выполнения](#управление-настройками-во-время-выполнения)
- [Настройки потребления](#настройки-потребления)
- [Политика ожидания пустой очереди](#политика-ожидания-пустой-очереди)
- [Глобальные переопределения DI](#глобальные-переопределения-di)
- [Настройки публикации](#настройки-публикации)
- [Сериализация](#сериализация)
- [Мультитенантность](#мультитенантность)
- [Метаданные сообщений](#метаданные-сообщений)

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
[`Configuration/Readme-ru.md`](../../Sa.Outbox.PostgreSql/Configuration/Readme-ru.md#pgoutboxdeliveryoptions).

## Управление настройками во время выполнения

`IOutboxConsumerManager` позволяет менять настройки без перезапуска:

```csharp
// Атомарный свап — новый снимок применяется атомарно
manager.Apply("orders", s => s with { MaxBatchSize = 64 });

// Пауза / Возобновление
manager.Pause("orders");
manager.Unpause("orders");

// Подписка на изменения
using var sub = manager.Subscribe("orders", updated =>
{
    // реакция на изменение настроек
});

// Проверка состояния
bool paused = manager.IsPaused("orders");
bool registered = manager.IsRegistered("orders");

// Удаление (удаляет настройки И.detach внешний контроль)
manager.Unregister("orders");

// Список всех групп
var allGroups = manager.GetAllConsumerGroupIds();
```

У каждого члена есть и перегрузка с `OutboxGroupKey(providerKey, groupId)`: при нескольких
провайдерах один и тот же id группы может существовать под разными ключами, поэтому строковые
перегрузки адресуют провайдера по умолчанию и бросают ошибку неоднозначности, если id не уникален.
Строковые ключи и их перегрузки сохранены для однопровайдерных приложений.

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

## Политика ожидания пустой очереди

Backoff пустой очереди включается на каждую группу отдельно. Задайте базовый `Interval` (пока идёт работа) и предел `IdleMaxInterval` (пока пусто):

```csharp
builder.Services.AddSaOutbox(builder => builder
    .WithDeliveries(d => d
        .AddDelivery<OrderConsumer, OrderPlaced>("orders", (_, cs) => cs
            .WithInterval(TimeSpan.FromSeconds(5))      // 5 с, пока идёт работа
            .WithIdleBackoff(TimeSpan.FromMinutes(2))   // рост до 2 мин, пока пусто
        )
        .AddDelivery<AuditConsumer, AuditEvent>("audit", (_, cs) => cs
            .WithInterval(TimeSpan.FromSeconds(1))
            .WithFixedInterval()                        // оставить группу отзывчивой
        )
    ));
```

DI-значение по умолчанию — `ExponentialIdleWaitStrategy` (x2 за пустой опрос, джиттер 20%); он неактивен, пока группа не вызовет `WithIdleBackoff`. Переопределить алгоритм глобально можно по типу или экземпляром:

```csharp
builder.Services.AddSaOutbox(builder => builder
    .WithDeliveryBatcher<MyBatcher>()                                   // свой расчёт размера батча
    .WithIdleWaitStrategy(new ExponentialIdleWaitStrategy(1.5, 0.3))   // свои multiplier / jitter
    // или: .WithIdleWaitStrategy<MyIdleStrategy>()                     // полностью своя IEmptyQueueWaitStrategy
);
```

Пример собственной реализации `IEmptyQueueWaitStrategy` — в [`Delivery/Readme-ru.md`](../Delivery/Readme-ru.md) → *Настройка политики ожидания*.

---

## Глобальные переопределения DI

```csharp
builder.Services.AddSaOutbox(builder => builder
    .WithDeliveryBatcher<MyBatcher>()          // свой расчёт размера батча
    .WithIdleWaitStrategy<MyIdleStrategy>()    // своя стратегия ожидания пустой очереди
);
```

Оба необязательны: `IDeliveryBatcher` по умолчанию — `DeliveryBatcher` (проброс `MaxBatchSize`), `IEmptyQueueWaitStrategy` — `ExponentialIdleWaitStrategy`. Стратегия ожидания по умолчанию неактивна, пока группа не включит её через `WithIdleBackoff(maxInterval)`, поэтому «из коробки» опрос идёт с фиксированным `Interval`.

---

## Настройки публикации

`WithPublishSettings` настраивает `OutboxPublishSettings` (сейчас — `MaxBatchSize`, по умолчанию 256) для одного
скоупа outbox:

```csharp
builder.Services.AddSaOutbox(builder => builder
    .WithPublishSettings((_, settings) => settings.WithMaxBatchSize(1024)),
    scopeKey: "billing");
```

Запись неизменяемая, поэтому делегат получает текущий экземпляр и возвращает следующий. Таков
контракт: `Action<OutboxPublishSettings>` мог изменить только копию, которую никто не читал, из-за
чего каждый вызов был тихим no-op. **Миграция:** вызов в форме `Action` перепишите как
`(_, settings) => settings.WithMaxBatchSize(n)`; лямбда с телом должна возвращать настройки.

Делегат ключуется скоупом outbox, поэтому у каждого провайдера свои настройки публикации; default
провайдер дополнительно отдаёт их без ключа. Несколько вызовов для одного скоупа складываются в
порядке регистрации — каждый получает результат предыдущего, — а повторный `AddSaOutbox` для того же
скоупа заменяет ранее записанные колбэки, а не применяет их дважды.

### Ошибки публикации

Ошибка хранилища приходит как `Sa.Outbox.Exceptions.OutboxPublishException`. В нём есть `Sent`
(сколько сообщений было **принято** до упавшего чанка) и `Items` (payload id и trace id каждого
сообщения этого чанка). Повтор сохраняет тот же trace id только если его передал вызывающий; id,
сгенерированный outbox, приходит для корреляции и идемпотентности, но вернуть его обратно через
`PublishBatchAsync` нельзя. `Sent` и `Items` — best effort, а не точный реестр: предыдущие чанки остаются
принятыми, а провайдер, который сначала пишет, а потом делает свою служебную запись (Redis добавляет
записи стрима до обновления набора тенантов), может успеть сохранить часть сообщений из `Items`.
Поэтому повтор — at-least-once и должен быть идемпотентен по payload id. Публикация внутри
транзакции вызывающего меняет смысл `Sent`: до её коммита ничего не закоммичено, поэтому предыдущие
чанки откатятся вместе с ней. Отмена, ошибки аргументов и неподдерживаемый контекст публикации не
оборачиваются и доходят до вызывающего без изменений; всё остальное, включая неожиданную ошибку
провайдера, считается ошибкой хранилища, чтобы упавший чанк не потерялся. Перегрузки с группировкой
по тенантам (`PublishBatchAsync(messages, getTenantId)` и вариант для `IOutboxPublishable`) публикуют тенантов
по очереди, но при сбое в поздней группе `Sent` всё равно содержит всё, что приняли предыдущие.

---

## Сериализация

`IOutboxMessageSerializer` живёт в ядре (`Sa.Outbox.Serialization`) и является **единой**
стратегией сериализации: провайдер сохраняет ровно то, что она записала, и читает то, что она
произвела. Сериализатор регистрируется один раз и действует и на публикацию, и на доставку, для
любого провайдера.

По умолчанию ядро регистрирует `JsonOutboxMessageSerializer` (UTF-8 JSON, на рефлексии) как
fallback. Провайдер без собственного сериализатора использует его; заменить можно на уровне ядра —
одним вызовом для всех провайдеров — или через `WithMessageSerializer(...)` провайдера:

```csharp
builder.Services
    .AddSaOutbox(builder => builder
        .WithMessageSerializer<MyJsonSerializer>()   // либо инстанс, либо фабрика
    )
    .AddSaOutboxUsingPostgreSql(cfg => cfg.WithDataSource(...));
```

```csharp
// Только для этого провайдера PostgreSQL.
builder.Services.AddSaOutboxUsingPostgreSql(cfg => cfg
    .WithMessageSerializer(MyJsonSerializer.Instance));
```

Реализуйте `Sa.Outbox.Serialization.IOutboxMessageSerializer`. Настройка в ядре задаёт общий сериализатор. PostgreSQL переопределяет его только для своего ключа, включая ключ по умолчанию.

`OutboxPayloadCodec` — парный мост в байты для провайдеров, которые хранят payload отдельным
массивом (stream-ы Redis): сериализует через пул-стрим и возвращает массив точного размера.

Для Native AOT подайте сериализатор на source-generated `JsonSerializerContext` (или другой
формат без рефлексии) и разверните его и на публикующей, и на потребляющей стороне до публикации
первого сообщения.

---

## Мультитенантность

Арендатор задаётся выбором **одного** из режимов ниже — они взаимоисключающие,
поэтому в одной регистрации используется лишь одна цепочка.

```csharp
// Режим 1: фиксированный список ID арендаторов
.WithTenants((_, ts) => ts.WithTenantIds(1, 2, 3))
```

```csharp
// Режим 2: автодетект арендаторов из сообщений в рантайме
.WithTenants((_, ts) => ts.WithAutoDetect())
```

Сам детектор — забота провайдера: пакет-провайдер поставляет свой (PostgreSQL читает колонку
арендатора из таблицы сообщений), а собственный подключается на уровне провайдера —
`AddOutboxProvider(..., p => p.WithTenantDetector<MyDetector>())`, см.
[`PlugServices/Readme-ru.md`](../PlugServices/Readme-ru.md). Параллелизм по арендаторам — это настройка
консьюмер-группы, а не источника арендаторов: `WithPerTenantMaxDegreeOfParallelism(3)` (или
`WithTenantMaxParallelism()` — один воркер на ядро) у `OutboxConsumerSettingsBuilder`.

> **Примечание:** `WithTenantIds`, `WithTenantSource` и `WithTenantProvider` все
> помечают источник арендаторов как авторитетный, отключая автодетект внутри
> (эквивалент добавления `.WithNoAutoDetect()`). Любой из них можно сочетать с
> параллелизмом по арендаторам на уровне консьюмера, но никогда — с цепочкой автодетекта выше. Как только
> любой из них вызван, ветка автодетекта через plug-сервис пропускается и
> переданный список/источник/провайдер используется без изменений.
>
> Два режима взаимоисключающие и проверяются на этапе конфигурации: вызов
> `WithAutoDetect()` после любого из них бросит <c>InvalidOperationException</c> вместо
> тихого игнорирования явного источника. Выберите один режим на регистрацию.

---

## Метаданные сообщений

```csharp
// Вариант 1: явный partName и резолвер PayloadId
options.AddMetadata<MyMessage>(partName: "orders", getPayloadId: m => m.Id);

// Вариант 2: вывод из IOutboxPublishable
options.AddMetadata<MyMessage>();

// Вариант 3: также задать trace id на каждое сообщение
options.AddMetadata<MyMessage>(
    partName: "orders",
    getPayloadId: m => m.Id,
    getTraceId: m => m.TraceId);
```

`trace_id` идентифицирует трейс, в котором опубликовано сообщение, от начала до конца. Он
резолвится для каждого сообщения сначала из `getTraceId`, затем из `IOutboxPublishable.GetTraceId()`,
затем из trace id текущей activity (см. *OpenTelemetry* ниже); сообщение, не задавшее ничего из
этого, получает `Guid` v7, сгенерированный при публикации. Поэтому сообщения, опубликованные вместе
внутри одной activity, делят её trace id, и `GetByTraceIdAsync` вернёт их все; задавайте id на
каждое сообщение, если нужно значение, уникальное для одного сообщения. Вызывающему, которому id
нужен позже, следует задать свой: `PublishBatchAsync` возвращает число сообщений, а не сгенерированные id. Id
сохраняется вместе с сообщением, доступен как `IOutboxContext.TraceId` при доставке и может быть
найден через `IPgOutboxMessageTracker.GetByTraceIdAsync` в провайдере PostgreSQL.

Один интерфейс поддерживает явный TraceId для одиночной и пакетной публикации.

```csharp
IOutboxMessagePublisher publisher = provider.GetRequiredService<IOutboxMessagePublisher>();
await publisher.PublishAsync(order, tenantId: 1,
    options: new(TraceId: myTrace), cancellationToken: ct);
```

Параметры также принимают `Context` транзакции. Явный TraceId применяется ко всем сообщениям вызова.

## OpenTelemetry

Outbox пишет activities в собственный `ActivitySource`. Зависимости на OpenTelemetry нет:
`ActivitySource` входит в фреймворк, экспортёр живёт в приложении. По умолчанию без слушателя
Outbox не создаёт Activity.

Любое имя можно не задавать. Незаданное имя собирается в рантайме как `{ApplicationName}.<суффикс>`,
где `ApplicationName` — имя entry assembly (или имя application domain, если entry assembly нет).
Поэтому два приложения, пишущие в один бэкенд, различимы без единой строки кода: для процесса
`Billing.Api` источник называется `Billing.Api.Sa.Outbox`, а спан публикации —
`Billing.Api.outbox.publish`.

```csharp
// Один префикс для всех производных имён. AddSaOutbox уже регистрирует источник, а без префикса
// берётся имя сборки — вызов ниже нужен только чтобы задать своё.
services.AddOutboxTelemetry(o => o.WithPrefix("Billing.Api"));
```

Явно заданные имена переопределяют вывод и используются как есть; остальные сохраняют префикс:

```csharp
services.AddOutboxTelemetry(o =>
{
    o.WithPrefix("Billing.Api");
    o.PublishSpanName = "billing.publish";   // без префикса, как задано
    o.Enabled = false;                       // не писать спаны вообще
});
```

| Настройка | Итоговое имя по умолчанию при `ApplicationName = "Billing.Api"` |
|---|---|
| `SourceName` | `Billing.Api.Sa.Outbox` |
| `PublishSpanName` | `Billing.Api.outbox.publish` |
| `StoreSpanName` | `Billing.Api.outbox.store` |
| `MessageSpanName` | `Billing.Api.outbox.message` |

В tracer provider регистрируется **итоговое** имя источника — единственное, которое нужно
продублировать:

```csharp
builder.Services.AddOpenTelemetry()
    .WithTracing(t => t
        .AddSource("Billing.Api.Sa.Outbox")      // telemetry.Names.SourceName
        .AddOtlpExporter());
```

| Спан | Kind | Где | Атрибуты |
|---|---|---|---|
| publish | `Producer` | один на вызов публикации | `outbox.part`, `outbox.tenant_id`, `messaging.batch.message_count` |
| store | `Client` | один на чанк bulk-записи | `outbox.operation` (`insert`), `outbox.provider`, `messaging.batch.message_count` |
| message | `Consumer` | автоматически при MaxBatchSize = 1, вручную для пакетов | `messaging.message.id`, `outbox.trace_id`, `outbox.attempt` |

Тик планировщика и вызовы rent / settle по тенантам намеренно **не** спаны: один тик на группу на
каждый интервал, умноженный на число тенантов, утопил бы реальные трейсы сообщений. Их сигнал —
число взятых и обработанных сообщений, латентность хранилища — место в метриках, а не в трейсах.

Для групп с `WithMaxBatchSize(1)` Outbox автоматически устанавливает `Activity.Current`
на время `ConsumeAsync`. Стандартный `HttpClient` передаёт W3C `traceparent` без ручной
установки заголовков. После завершения или исключения прежняя Activity восстанавливается.

Для передачи контекста без слушателя или при `Enabled = false` включите
`PropagateWithoutListener`. Если спан не создан, Outbox создаст отдельную Activity
для сообщения с TraceId. По умолчанию эта опция выключена.

Пакетный обработчик управляет контекстом каждого сообщения сам, даже когда в пакете
оказалось только одно сообщение.

```csharp
for (int i = 0; i < messages.Length; i++)
{
    var ctx = messages.Span[i];
    using Activity? span = telemetry.StartConsume(ctx);   // трейс, в котором сообщение опубликовано
    await HandleAsync(ctx, ct);
    ctx.Ok();
}
```

`OutboxTelemetry` регистрируется в `AddSaOutbox`; внедрите его, чтобы вызвать `StartConsume`.

### Trace id = trace id OpenTelemetry

Trace id сообщения резолвится в таком порядке:

1. явный `traceId` из `PublishAsync`;
2. `AddMetadata`;
3. `IOutboxPublishable.GetTraceId()`;
4. W3C trace id спана публикации — или `Activity.Current`, если спан outbox не сэмплировался;
5. сгенерированный `Guid` v7.

Шаг 4 и делает `IOutboxContext.TraceId` равным trace id OpenTelemetry того запроса, который породил
сообщение, без кода в приложении. Явно заданный id по-прежнему выигрывает.

`TraceId` — это `Guid`; и он, и W3C trace id занимают 128 бит, поэтому преобразование без потерь —
но только через hex:

```csharp
string hex = OutboxTraceIds.ToHex(traceId);            // 32 символа, как показывает Jaeger/Tempo
Guid back = OutboxTraceIds.FromHex(headerValue);       // 32 hex-символа или GUID с дефисами
ActivityTraceId id = OutboxTraceIds.ToActivityTraceId(traceId);
```

Не преобразуйте через `Guid.ToByteArray()`: W3C trace id — big-endian, а раскладка байт `Guid` —
нет, и id молча изменится. `OutboxTraceIds.TryFromHex` намеренно отвергает 64-битные id и
произвольные строки, а не дополняет и не хеширует их: выдуманный id не найти в системе, которая его
породила.

При публикации из ASP.NET Core Outbox автоматически берёт W3C TraceId из текущей Activity.
Если итоговый TraceId совпадает с активным, провайдер сохраняет SpanId и флаги Activity
публикации или окружающей Activity.
При `WithMaxBatchSize(1)` Outbox автоматически открывает Activity на время `ConsumeAsync`.
Если вы уже вызываете `StartConsume` вручную, уберите вызов или задайте
`AutoStartConsumerSpan = false`, чтобы не получить два спана на сообщение.
В пакетном режиме вызывайте `using var span = telemetry.StartConsume(message);` в цикле.
Для передачи TraceId в `HttpClient` и повторный `PublishAsync` без слушателя включите
`services.AddOutboxTelemetry(o => o.PropagateWithoutListener = true);`.
Для старых записей и при несовпадении TraceId используется условный родитель в том же трейсе.
Outbox не переносит `tracestate` и baggage.

Поддерживаются payload-ы и `class`, и `struct`. Для value-типа зарегистрируйте метаданные
(`AddMetadata<T>()`, если он реализует `IOutboxPublishable`, или
`AddMetadata<T>(partName, getter)`), чтобы PayloadId резолвился через типизированный делегат.
Незарегистрированный struct, реализующий `IOutboxPublishable`, тоже работает, но fallback
боксит payload.
