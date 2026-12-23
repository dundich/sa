# Sa.Outbox.PostgreSql

## Миграция на 0.23

**До запуска новых обработчиков и публикаций** выполните миграцию через
`IPartitionMigrationService.MigrateAsync`. Фоновая миграция может завершиться уже после первого
запроса. Для ручной миграции таблицы сообщений версии 0.22 подставьте имя корневой таблицы
и настроенные имена колонок. Старые строки получат нули и сохранят привязку по TraceId.

```sql
ALTER TABLE <message_table>
  ADD COLUMN IF NOT EXISTS msg_span_id BIGINT NOT NULL DEFAULT 0,
  ADD COLUMN IF NOT EXISTS msg_trace_flags SMALLINT NOT NULL DEFAULT 0;
```

Публикация использует `IOutboxMessagePublisher.PublishAsync` для одного сообщения и
`PublishBatchAsync` для коллекции. Оба метода принимают `OutboxPublishOptions` и возвращают
`ValueTask<ulong>` с количеством принятых сообщений. Во внешней транзакции это количество
ещё не подтверждает commit. Группировка по tenant доступна через extensions.

```csharp
await publisher.PublishAsync(message, tenantId: 1, cancellationToken: ct);
await publisher.PublishBatchAsync(messages, tenantId: 1,
    options: new(TraceId: traceId), cancellationToken: ct);
```

`PublishSingle`, `Publish`, `PublishSingleWithTrace` и `IOutboxMessagePublisherWithTrace`
удалены. `AddMetadataWithTraceId` заменён на `AddMetadata` с необязательным `getTraceId`.
В PostgreSQL транзакция передаётся через `PgOutboxPublishOptions.InTransaction(tx, traceId)`.
Redis отклоняет ненулевой `Context` до записи.

Приоритет TraceId — параметры вызова, metadata, активная W3C Activity, UUID v7.
`Guid.Empty` означает отсутствие переопределения. ASP.NET Core Activity наследуется автоматически,
в том числе при отключённой телеметрии Outbox. TraceId может объединять несколько сообщений.
Явный TraceId задаёт корреляцию сообщения и не меняет Activity HTTP-запроса.


**Русский** | [English](Readme.md)

AOT-библиотека для реализации паттерна **Transactional Outbox** с использованием PostgreSQL в .NET приложениях.
Обеспечивает гарантированную доставку сообщений с поддержкой мультитенантности, конкурентной обработки и расширенным управлением консьюмерами.

> [!WARNING]
> В одной таблице сообщений для одного тенанта и раздела (part) короткие имена CLR-типов должны различаться. Маршрутизация использует `typeof(TMessage).Name`, поэтому `Billing.OrderCreated` и `Warehouse.OrderCreated` совпадают, как и варианты одного generic-типа с разными аргументами. Для изоляции используйте разные таблицы или разные значения part. Одних только разных групп потребителей недостаточно.

## Установка

```bash
dotnet add package Sa.Outbox.PostgreSql
```

## Содержание

- [Установка](#установка)
- [На что это похоже](#на-что-это-похоже) — сравнение модели с Redis Stream и Kafka
- [Быстрый старт](#быстрый-старт-5-минут)
- [Публикация внутри транзакции вызывающего кода](#публикация-внутри-транзакции-вызывающего-кода)
- [Настройка](Setup/Readme-ru.md)
  - [Настройки группы из конфигурации (`configurationKey`)](Setup/Readme-ru.md#настройки-группы-из-конфигурации-configurationkey)
  - [Справочник настроек `OutboxConsumerSettingsBuilder`](Setup/Readme-ru.md#справочник-настроек-outboxconsumersettingsbuilder)
  - [Бюджет латентности сразу для всех групп](Setup/Readme-ru.md#бюджет-латентности-сразу-для-всех-групп)
  - [Runtime-управление настройками](Setup/Readme-ru.md#runtime-управление-настройками)
- [Жизненный цикл сообщения](Lifecycle/Readme-ru.md)
- [Статусы результата](#статусы-результата)
- [Отслеживание (read-only)](#отслеживание-read-only)
  - [Метрики backlog](#метрики-backlog)
- [Архитектура БД](#архитектура-бд)
- [Массовая вставка](Bulk/Readme-ru.md)
- [Требования](#требования)
- [Лицензия](#лицензия)

Подробная конфигурация (таблицы, миграции, очистка, `PgPollingSettings`) — в [`Configuration/Readme-ru.md`](Configuration/Readme-ru.md).

У внутренностей провайдера свои readme: [`Commands/Readme-ru.md`](Commands/Readme-ru.md) (команды
доступа к данным и батчинг), [`SqlBuilder/Readme-ru.md`](SqlBuilder/Readme-ru.md) (SQL-шаблоны),
[`TypeResolve/Readme-ru.md`](TypeResolve/Readme-ru.md) (кэш тип ↔ хеш).

## На что это похоже

По модели работы это ближе к **Redis Stream** и **Kafka**, чем к классическому «outbox → брокер»:

| | Redis Stream | Kafka | здесь |
|---|---|---|---|
| Лог | `XADD` в stream | append-only партиция | `__msg$` + `msg_seq` (BIGSERIAL) |
| Группы | `XGROUP` / `XREADGROUP` | consumer group | `consumer_group` в настройках группы |
| Курсор | last-delivered-id на группу | `__consumer_offsets` | `__offset$.group_offset_seq` на `(group, tenant)` |
| Партиции | — | partition | `(tenant, part)` → дневные листья |
| Доставка | PEL + `XACK`, claim по таймауту | poll + commit offset | `task_lock_expires_on` + `msg.Ok()/Warn()/…` |
| Порядок | в пределах stream | в пределах партиции | в пределах `(tenant, part)` |
| Retention | `XTRIM` / `MAXLEN` | по времени или размеру | `DROP PARTITION` по дням |

Чем это **не** является: классическим «положили в outbox, отдельный релей отправил в Kafka/RabbitMQ».
Здесь нет брокера, нет CDC/Debezium и нет процесса-релея — сами таблицы PostgreSQL и есть и лог, и
очередь, а консьюмер читает прямо из базы. Если нужна шина, эту роль может играть эта же схема:
группы потребителей дают тот же fan-out.

Чего нет по сравнению с настоящим брокером:

- сетевого протокола и клиентских библиотек — «брокер» это схема PostgreSQL;
- динамического ребаланса: группы статические (регистрируются в DI), а параллелизм внутри группы —
  это `SKIP LOCKED`, а не раздача партиций;
- глобального порядка: он есть только внутри `(tenant, part)`;
- retention по offset: удаляются целые дневные партиции;
- как шина работает только в пределах одной базы — это общая схема, а не сетевой транспорт.

---

## Быстрый старт (5 минут)

Полный рабочий пример — скопируйте, вставьте, запустите:

```csharp
using Microsoft.Extensions.Hosting;
using Sa.Outbox;
using Sa.Outbox.Delivery;
using Sa.Outbox.PostgreSql;
using Sa.Outbox.Publication;
using Sa.Outbox.PostgreSql.Configuration;
using Microsoft.Extensions.DependencyInjection;

IHost host = Host.CreateDefaultBuilder()
    .ConfigureServices(services => services
        .AddSaOutboxUsingPostgreSql(
            pg => pg
                .WithConnectionString("Host=localhost;Database=outbox_db;Username=postgres")
                .WithSchema("outbox")
                .WithOutboxSettings((_, settings) =>
                    settings.CleanupSettings.WithRetentionPeriod(TimeSpan.FromDays(30))),
            builder => builder
                .WithTenants((_, t) => t.WithTenantIds(1, 2, 3))
                .WithDeliveries(b => b
                    .AddDeliveryScoped<OrderConsumer, OrderCreated>((_, s) =>
                    {
                        s
                            .WithInterval(TimeSpan.FromSeconds(5))
                            .StartImmediately()
                            .WithMaxBatchSize(16)
                            .WithMaxDeliveryAttempts(3)
                            .WithLockDuration(TimeSpan.FromSeconds(10))
                            .WithLookbackInterval(TimeSpan.FromDays(7));
                    })
                ))
    )
.Build();

// Публикация сообщения
var publisher = host.Services.GetRequiredService<IOutboxMessagePublisher>();
await publisher.PublishBatchAsync([
    new OrderCreated("order-42", "Премиум виджет"),
    new OrderCreated("order-43", "Стандартный гаджет")
], tenantId: 1);

// Запуск (консьюмеры автоматически подхватят сообщения)
await host.RunAsync();


// ─── Ваши типы ────────────────────────────────────────────────

public sealed record OrderCreated(string PayloadId, string ProductName);

public sealed class OrderConsumer : IConsumer<OrderCreated>
{
    public ValueTask ConsumeAsync(
        OutboxConsumerSettings settings,
        OutboxMessageFilter filter,
        ReadOnlyMemory<IOutboxContextOperations<OrderCreated>> messages,
        CancellationToken ct)
    {
        foreach (var msg in messages.Span)
        {
            Console.WriteLine($"[{filter.ConsumerGroupId}] {msg.Payload.ProductName}");
            msg.Ok();   // ← отметить успех
        }

        return ValueTask.CompletedTask;
    }
}
```

Всё остальное библиотека берёт на себя:
- Создание таблиц и партиционирование
- Массовую вставку через BINARY COPY
- Конкурентную обработку через `SKIP LOCKED`
- Повтор / отложенный повтор / фиксацию ошибок
- Автоматическую очистку старых партиций
- Self-bootstrapping настроек консьюмера в `IOutboxConsumerManager`

---

## Публикация внутри транзакции вызывающего кода

Обычно каждый `PublishBatchAsync(...)` пишет на собственном подключении и сразу коммитится (auto-commit).
Когда запись в outbox должна закоммититься **атомарно** с вашими собственными изменениями в БД
(классическая транзакционность outbox), публикуйте внутри `NpgsqlTransaction`, которым управляете вы:

```csharp
using Sa.Outbox.PostgreSql.Publication;   // PgOutboxPublisherExtensions
using Sa.Outbox.Publication;
using Sa.Data.PostgreSql;                 // IPgDataSource / PgTransaction

// Транзакцию открывает базовый data source PostgreSQL:
IPgDataSource dataSource = services.GetRequiredService<IPgDataSource>();
await using PgTransaction sqlTx = await dataSource.BeginTransactionAsync(ct);

// Строки outbox уходят в транзакцию вызывающего кода:
await publisher.PublishBatchAsync(events, tenantId: 1,
    options: PgOutboxPublishOptions.InTransaction(sqlTx.Transaction), cancellationToken: ct);

// ... ваши собственные INSERT на sqlTx.Connection / sqlTx.Transaction ...

await sqlTx.CommitAsync(ct);     // строки outbox становятся видимыми атомарно с вашими изменениями
// -- dispose без commit (или RollbackAsync) откатывает всё, включая строки outbox
```

`PgOutboxPublishOptions.InTransaction(transaction, traceId)` создаёт параметры для обоих методов публикации. Binary COPY использует подключение переданной транзакции. Commit, rollback и dispose выполняет вызывающий код. Автоматический retry внутри внешней транзакции отключён.

Если контекст не передан — работает обычный auto-commit. Специально **нет никакого ambient/implicit
scope** — транзакция всегда передаётся явным аргументом.

Проверки:

- Транзакция обязана принадлежать **той же базе данных** (host / port / database), что и data source
  outbox — чужая транзакция выбрасывает `InvalidOperationException` до записи чего-либо.
- Подключение должно быть открытым, а транзакция — его собственной активной транзакцией; иначе
  `InvalidOperationException`.

> **Служебные записи** (`EnsureMsgParts`) всегда выполняются на собственном подключении outbox,
> вне вашей транзакции, поэтому после отката публикации могут остаться пустая партиция (или строка
> в реестре типов) — безвредный мусор, который убирают штатные задачи очистки.
>
> **Про блокировки:** пока ваша транзакция открыта и уже писала в партицию, DDL-партиционирование из
> другой публикации на том же data source (например, первое сообщение нового тенанта) может ждать
> завершения вашей транзакции. Коммитьте (или откатывайте) до того, как продолжите публиковать вне
> транзакции.

---

## Настройка

Пошаговая настройка — тенанты, регистрация консьюмеров, подключение, сериализация, обработка
«ядовитых» сообщений, таблицы и ручной запуск задач — в отдельном документе: [Setup/Readme-ru.md](Setup/Readme-ru.md).

## Жизненный цикл сообщения

Путь сообщения от `PublishBatchAsync(...)` до `Ok()` — материализация, аренда, статусы и группы
потребителей — в отдельном документе: [Lifecycle/Readme-ru.md](Lifecycle/Readme-ru.md).

## Статусы результата

После обработки каждого сообщения вызовите ровно один метод:

| Метод | Когда использовать | Что дальше |
|---|---|---|
| `msg.Ok()` | Всё прошло успешно | Статус записан, строка больше не арендуется (удаляется с партицией) |
| `msg.Created()` | Создан побочный ресурс | Статус записан, строка больше не арендуется |
| `msg.Accepted()` | Принято в асинхронную обработку | Статус записан, строка больше не арендуется |
| `msg.NoContent()` | Обработано, данных нет | Статус записан, строка больше не арендуется |
| `msg.Fail(ex)` | Неустранимая ошибка | Запись в `__error$`, без повтора |
| `msg.Warn(ex)` | Временная проблема (сеть, таймаут) | Снова арендуется после окна батчинга |
| `msg.Postpone(ts)` | Нужно подождать перед повтором | Повтор после `ts` |
| `msg.Retry(ts, reason)` | Повтор с метаданными | Повтор с информацией о попытке |
| `msg.Aborted(reason)` | Намеренно пропустить | Отмечено как пропущенное, без повтора |
| `msg.ErrorMaxAttempts()` | Исчерпан максимум попыток | Запись в `__error$`, без повтора |

`Error`/`Error5xx` и `ErrorMaxAttempts` дополнительно передаются в `IPgOutboxPoisonHandler` до
записи статуса; см. [Обработчик «ядовитых» сообщений](Setup/Readme-ru.md#5-обработчик-ядовитых-сообщений-permanent-failures).

---

## Отслеживание (read-only)

`IPgOutboxMessageTracker` отвечает на вопрос «что случилось с сообщением, которое я опубликовал»,
без ручного SQL. Провайдер регистрирует его сам — по ключу outbox-скоупа, плюс без ключа для
дефолтного:

```csharp
IPgOutboxMessageTracker tracker = serviceProvider.GetRequiredService<IPgOutboxMessageTracker>();

IReadOnlyList<PgOutboxMessageTrace> traces = await tracker.GetAsync(
    payloadId: orderId,
    tenantId: 1,
    part: "orders",                                  // необязательное сужение партиции
    fromDate: DateTimeOffset.UtcNow.AddDays(-2),     // окно по умолчанию — 7 дней
    cancellationToken: ct);

foreach (PgOutboxMessageTrace trace in traces)
{
    Console.WriteLine($"{trace.MessageId} seq={trace.MsgSeq} loaded={trace.IsLoaded}");

    foreach (PgOutboxDeliveryState delivery in trace.Deliveries)   // по одной на consumer group
    {
        Console.WriteLine(
            $"  {delivery.ConsumerGroup}: {delivery.StatusCode} attempt={delivery.Attempt} " +
            $"terminal={delivery.IsTerminal} stuck={delivery.IsStuck} " +
            $"error={delivery.ErrorType}: {delivery.ErrorMessage}");
    }
}

// История попыток (только завершённые доставки) из __log$:
IReadOnlyList<PgOutboxDeliveryAttempt> history = await tracker.GetHistoryAsync(
    payloadId: orderId, tenantId: 1, consumerGroup: "orders_group");

// Сообщение, опубликованное с переданным trace id (см. AddMetadata):
IReadOnlyList<PgOutboxMessageTrace> traced = await tracker.GetByTraceIdAsync(
    traceId: orderTraceId, tenantId: 1, cancellationToken: ct);
```

`GetByTraceIdAsync` — прямой ответ на «что случилось с сообщением, которое я только что опубликовал»,
когда publish-сторона передала trace id: все сообщения с этим id, каждое со своим состоянием по
каждой consumer group. Trace id не обязательно уникален для сообщения — bulk-публикация или request
activity ставит один id на все произведённые сообщения, — поэтому результат может содержать несколько
сообщений в порядке публикации. Чтение ограничено `TrackingLimits.MaxRows` строками (по строке на
сообщение и группу) и падает вместо усечения, если трейс больше; для большого трейса используйте
`SearchAsync` с `PgOutboxTaskQuery.TraceId`. Пустой `Guid` отвергается: это значение строки,
записанной до миграции с `msg_trace_id`. `PgOutboxMessageTrace.TraceId` возвращает id и во всех
остальных результатах трекинга.

Что означает результат:

| Поле | Смысл |
|---|---|
| `Deliveries` пуст | сообщение сохранено, но ни одна группа его ещё не забирала — это **не** `Pending` |
| `StatusCode` + `StatusMessage` | последний статус от потребителя (`Pending` = загружено, но не арендовано) |
| `Attempt` | `delivery_attempt`; `Postpone` намеренно его не увеличивает |
| `LockExpiresOn` | когда задача снова станет доступна; `null` — аренды ещё не было |
| `IsStuck` | `Processing` с истёкшей арендой — упавший воркер, а не ошибка |
| `IsTerminal` | без ручного перезапуска доставки больше не будет |
| `ErrorType` / `ErrorMessage` | строка `__error$`; `Warn` её не пишет |
| `GetHistoryAsync` | все завершённые попытки, от старых к новым — единственный взгляд «как менялось» |

Для страницы сообщений, здоровья очереди и саппорта:

```csharp
IReadOnlyList<PgOutboxMessageTrace> page = await tracker.GetManyAsync(orderIds, tenantId: 1, ct);
IReadOnlyList<PgOutboxStatusCount> counts = await tracker.CountAsync(
    tenantId: 1, consumerGroup: "orders_group", ct);
PgOutboxMessagePayload? stored = await tracker.GetPayloadAsync(trace.MessageId, tenantId: 1, ct);
```

`GetManyAsync` — та же проекция с `msg_payload_id = ANY(@ids)`, пустые id отбрасываются, дубли
схлопываются. `CountAsync` отдаёт по строке на `(group, status)` с `Count` и `Stuck` (`Processing` с
истёкшей арендой) — ровно то, что нужно health-метрике, без чтения payload'ов. `GetPayloadAsync`
возвращает сохранённые байты, размер и имя типа из `__type$`; десериализуйте тем же
`IOutboxMessageSerializer`, что и провайдер.

`SearchAsync` — запрос для дашборда. Его единица — **task**, а не сообщение: статус, попытки и аренда
принадлежат одной consumer group. Пагинация keyset, поэтому глубокая страница стоит столько же,
сколько первая, *если считать OFFSET'ы*: пропущенных строк нет, есть только сравнение с курсором
(сама сортировка по-прежнему проходит по всему окну, см. ниже):

```csharp
IReadOnlyList<PgOutboxTaskEntry> failing = await tracker.SearchAsync(new PgOutboxTaskQuery
{
    TenantId = 1,
    ConsumerGroup = "orders_group",
    Statuses = [DeliveryStatusCode.Error501, DeliveryStatusCode.MaximumAttemptsError],
    Limit = 100,
}, ct);

// Следующая страница: курсор последней записи, а не offset.
if (failing.Count > 0)
{
    var next = await tracker.SearchAsync(new PgOutboxTaskQuery
    {
        TenantId = 1, ConsumerGroup = "orders_group", After = failing[^1].Cursor,
    }, ct);
}
```

Пустой набор `Statuses` не совпадает ни с чем. Сортировка идёт по `msg_seq`, индекса на который в
task-таблице нет — на больших очередях сочетайте фильтр по группе/статусу с узким окном.

Задайте `TraceId`, чтобы листать задачи одного трейса вместо сбора его через `GetByTraceIdAsync`:

```csharp
IReadOnlyList<PgOutboxTaskEntry> traced = await tracker.SearchAsync(new PgOutboxTaskQuery
{
    TenantId = 1,
    TraceId = orderTraceId,        // null = все сообщения; Guid.Empty отвергается
    ConsumerGroup = "orders_group",
    Limit = 100,
}, ct);
```

Фильтр по trace читается из таблицы сообщений, поэтому этот запрос присоединяет её; остальные
фильтры остаются на task-таблице. Один трейс может покрывать много сообщений (bulk-публикация или
request activity делят один id) — именно поэтому для большого трейса нужна постраничная выборка
задач.

`trace.Stage` — задокументированный worst-of по группам, которые загрузили сообщение: `Failed`,
если хоть одна группа закончила неустранимой ошибкой; иначе `InFlight`, если у какой-то группы ещё
есть запланированная работа; иначе `Settled`; `NotLoaded`, если никто ещё не забрал. Группы, которые
сообщение **не** загружали, в нём не видны — сверяйте с реестром хранилища:

```csharp
IReadOnlyList<PgOutboxConsumerGroup> groups = await tracker.GetConsumerGroupsAsync(tenantId: 1, ct);
IReadOnlyList<string> missing = trace.GetMissingGroups(groups.Select(g => g.ConsumerGroup));
```

`__offset$.group_offset_seq` показывает, докуда каждая группа дочитала: если `msg_seq` сообщения
больше offset группы, этой группе сообщение ещё даже не передавалось. У зарегистрированной, но так
и не запущенной группы строки offset нет вовсе.

### Requeue

`IPgOutboxMessageMaintenance` (регистрируется рядом с трекером) сбрасывает завершённую доставку, чтобы
группа доставила сообщение снова:

```csharp
int reset = await maintenance.RequeueAsync(
    payloadId: orderId, tenantId: 1, consumerGroup: "orders_group");

int resetById = await maintenance.RequeueByMessageIdAsync(trace.MessageId, tenantId: 1);
```

`PgOutboxPoisonMessage.TaskId`, который уже есть у poison-хендлера, — самый частый кандидат:

```csharp
int resetByTask = await maintenance.RequeueTaskAsync(poison.TaskId, tenantId: 1);
```

Сбрасываются только завершённые задачи: `Pending`/`Processing`/`Postpone`/`Retry`/`Warn` ещё
принадлежат конвейеру доставки, поэтому requeue не отбирает живую аренду и не отменяет
запланированный повтор. Курсор группы не трогается (строка задачи уже существует), а сам requeue
работает только в пределах lookback группы — по умолчанию семь дней. Доставка остаётся
at-least-once: потребитель увидит сообщение снова и должен быть идемпотентным.

Оговорки: `msg_payload_id` **не уникален**, поэтому результат — список; порядок доставки задаёт
`msg_seq`, а не v7-id; строки старше `DropPartsAfterRetention` (по умолчанию 30 дней) исчезают
вместе с партициями; публикация внутри транзакции вызывающего не видна трекеру до её COMMIT; а
`msg_payload_id` не индексирован, поэтому поиск сканирует подходящие дневные листья — для больших
таблиц сужайте `part`/`fromDate`. Дальше тот же запрос джойнит окно задач по `task.msg_id`, где
индекса тоже нет (первичный ключ таблицы задач начинается с `task_id`), так что и эта сторона —
сканирование дневных листьев задач в пределах окна; предикат тенанта приходит через джойн, а не
константой, поэтому качество отсечения партиций зависит от планировщика — проверяйте `EXPLAIN` на
большой очереди, прежде чем считать чтение трейса дешёвым.

`GetAsync`/`GetManyAsync`/`GetByMessageIdAsync` падают с `InvalidOperationException` выше
`TrackingLimits.MaxRows` (5000) строк вместо того, чтобы вернуть усечённый трейс, а `GetHistoryAsync`
ограничивает `limit` тем же числом; у `SearchAsync` свой `PgOutboxTaskQuery.MaxLimit` (1000). Граница
зашита в сам запрос, а не только в читатель: шаблоны `SqlTrackMessagesBy*`/`SqlTrackMessageById*` в
`SqlOutboxBuilder` заканчиваются `LIMIT 5001`, поэтому и скопированный запрос, запущенный вручную,
больше не вернёт — лишняя строка и есть то, что заставляет предел срабатывать громко, а не обрезать
молча.

### Метрики backlog

Провайдер регистрирует `IOutboxBacklogProbe` под своим ключом, поэтому gauge'и ядра
`outbox.backlog.messages` и `outbox.delivery.age` получают данные. Проба выполняет по одному
запросу `SqlTrackBacklog` на группу консьюмеров и агрегирует всех тенантов через
`tenant_id = ANY(...)`; предикаты повторяют `SqlLockAndSelect` — пять арендуемых статусов, lookback
группы (от начала суток) и batching window. Терминальные задачи и задачи старше lookback (или старше
`MaxTaskAge`, если он задан) в backlog не входят.

Измерение только читает, не берёт блокировок и выполняется не чаще раза в 30 секунд, поэтому
безопасно на живой очереди. Но по стоимости это не один опрос аренды: аренда читает одного тенанта и
останавливается на `max_batch_size`, а проба считает все строки в lookback группы у **всех** тенантов
провайдера, и `COUNT(*)` не может остановиться раньше — стоимость растёт с числом тенантов, глубиной
backlog и lookback группы, и `MaxTaskAge` ниже — ручка именно для этого. Отсутствующая (лениво
созданная) таблица задач и провайдер без тенантов читаются как «backlog пуст»: каждая запрошенная
группа получает ноль, а не ошибку и не пропавшую серию.

Измеряемое окно можно ограничить, если читать полный lookback по всем тенантам слишком дорого:

```csharp
services.AddSaOutboxUsingPostgreSql(pg => pg
    .WithOutboxSettings((_, settings) =>
        settings.BacklogSettings.MaxTaskAge = TimeSpan.FromHours(6)));
```

`MaxTaskAge` (по умолчанию не задан) только сокращает измерение: нижняя граница становится более
поздней из lookback группы и `now - MaxTaskAge`, поэтому задача старше этого предела не считается, а
`outbox.delivery.age` не может его превысить — очередь из одних старых задач читается как пустая.
Больше ничего не меняется: аренда по-прежнему определяется `LookbackInterval` группы, retention —
`DropPartsAfterRetention`. Значение читается один раз, при резолве сервисов провайдера, а
неположительное валит старт.

---

## Архитектура БД

```
📂 my_outbox (схема)
├── 📄 outbox__msg$      — Исходные сообщения (read-only, BINARY COPY)
├── 📄 outbox            — Очередь задач (read-write, SKIP LOCKED)
├── 📄 outbox__log$      — История доставки (read-only)
├── 📄 outbox__error$    — Перманентные ошибки (read-only)
├── 📄 outbox__type$     — Реестр тип ↔ хеш (read-only)
└── 📄 outbox__offset$   — Смещения групп (advisory lock)
```

### Под капотом

| Механизм | Что решает |
|---|---|
| **`msg_seq` (BIGSERIAL)** | Порядок вставки, назначаемый базой, и **сам** курсор потребления (`__offset$.group_offset_seq`). Денормализован в таблицу задач, чтобы `RETURNING msg_seq` двигал курсор тем же запросом |
| **UUID v7 message id** | Идентификатор, который генерирует приложение; ключ соединения `__msg$` с очередью задач. Для порядка **не** используется: он приходит из часов приложения, а они убегают и откатываются назад |
| **BINARY COPY** | Максимальная скорость массовой вставки |
| **SKIP LOCKED** | Безопасная конкуренция воркеров за задачи — и только за задачи. На единственной строке курсора «пропустить» означало бы «очередь пуста» при непустом бэклоге |
| **Advisory Locks** | Координация смещений на `(consumer group, tenant)` |
| **Лок публикации** | `pg_advisory_xact_lock` на `(tenant, part)` вокруг COPY — делает порядок `msg_seq` равным порядку коммитов, чтобы курсор `max(msg_seq)` не перескочил ещё коммитящуюся строку |
| **Индекс курсора** | `(msg_seq)` на `__msg$` — превращает чтение курсора в index range scan вместо Seq Scan всего окна lookback (замерено 56.8 ms → 0.166 ms на 7 × 40k строк) |
| **Дневные партиции** | Pruning оставляет опрос на нескольких листьях, а retention — это `DROP PARTITION` (индексы уходят вместе с листом), а не `DELETE` |
| **murmurHash3** | Компактная идентификация типов, кэшированная в `__type$` — см. [`TypeResolve/Readme-ru.md`](TypeResolve/Readme-ru.md) |
| **SqlCacheSplitter** | Дробит крупные многострочные INSERT/UPDATE на чанки до общей `DefaultMaxLen` (1024) — см. [`SqlBuilder/Readme-ru.md`](SqlBuilder/Readme-ru.md) и [`Commands/Readme-ru.md`](Commands/Readme-ru.md) |

---

## Массовая вставка

Правила публикации на больших объёмах и что мерить в проде — в отдельном документе:
[Bulk/Readme-ru.md](Bulk/Readme-ru.md).

## Миграция на 0.22

### Новая колонка: `msg_trace_id`

0.22 добавляет в таблицу сообщений колонку `msg_trace_id`. Существующая БД получает её из
post-хука Partitional (`SqlAddTraceIdColumnToMsgTable`), который выполняется на проходе миграции.
Индекс у колонки сознательно не создаётся: поиск по trace ограничен tenant + дневным окном и
сканирует отсечённые листья, как и неиндексированные поиски по payload id (см. правило про
индексы в `__msg$` в [Bulk/Readme-ru.md](Bulk/Readme-ru.md)). Новые бинарники ссылаются на колонку
на всех путях — публикация (список колонок `COPY`), доставка (захватываемые ординалы ридера) и все
проекции трекинга, — поэтому на немигрированной БД падает не только поиск по trace: публикация и
job доставки тоже падают с «column does not exist».

Расположите проход миграции относительно выката — в зависимости от настройки:

- `MigrationSettings.AsBackgroundJob = true` (по умолчанию): scheduled-job запускается с
  `StartImmediate`, то есть первый проход выполняется сразу после старта — но параллельно с job
  доставки и входящим трафиком, а не до них. Пока он не завершён, публикации и доставки падают с
  `OutboxPublishException`/ошибкой отсутствующей колонки. На здоровой БД проход быстрый (колонка
  получает константное значение по умолчанию, так что PostgreSQL не переписывает таблицу), но
  короткое стартовое окно остаётся.
- `MigrationSettings.AsBackgroundJob = false`: job отключён, и миграция — ответственность приложения:
  вызовите `IPartitionMigrationService.MigrateAsync` на этапе деплоя, до того как новые бинарники начнут
  обслуживать трафик.

Старые (0.21) бинарники против обновлённой схемы безопасны: список колонок `COPY` новую колонку не
упоминает, а строки, записанные ими, сохраняют значение по умолчанию `'{Guid.Empty}'` — поэтому
`GetByTraceIdAsync` и отвергает пустой `Guid`.

### Автоматический перевод курсоров (БД до `msg_seq`)

У БД, созданной до появления курсора `msg_seq`, у каждой группы `__offset$.group_offset_seq = 0`, а
реальная позиция лежит в legacy-колонке `group_offset` (UUID). Post-хук миграции
(`SqlTranslateLegacyCursors`) переводит её тем же проходом, который добавляет колонку: живой курсор
становится равен `min(msg_seq среди сообщений выше legacy-id) - 1`; если выше legacy-id нет ни одного
сообщения (группа была на вершине), он становится `max(msg_seq)` по тенанту. Руками ничего запускать
не нужно.

Шаг данных защищён условием `group_offset_seq = 0 AND group_offset <> empty`, поэтому проход только
по схеме на свежей или уже обновлённой БД не находит строк. Группа, у которой перевод законно равен
`0` — её legacy-курсор ниже самого первого сообщения, что бывает у неначавшей потребление группы,
инициализированной полом, — продолжает совпадать с условием, и оператор выполняется снова на каждом
проходе миграции, пока группа не продвинет курсор. Повторный проход — это скан партиций сообщений
тенанта: ограниченный retention, но не бесплатный.

Перевод консервативный — сообщение с бо́льшим `msg_id`, но меньшим `msg_seq` остаётся выше границы и
будет доставлено, поэтому цена — возможные дубликаты, но не пропуск (at-least-once). Если важен точный
исторический порядок, перенумеруйте `msg_seq` по `msg_id` отдельной одноразовой операцией; для
курсора это не требуется.

Две операционные заметки:

- `group_offset` этой версией только читается. Поэтому `group_offset_seq = 0`, выставленный вручную
  для перечитывания группы, будет отменён следующим проходом миграции, пока legacy-колонка хранит
  старую позицию.
- На большом legacy-тенанте шаг — это по одному скану партиций сообщений тенанта на каждую строку
  `(group, tenant)` внутри дедлайна прогона миграции (`RunTimeout`, по умолчанию 10 с на весь прогон).
  Если он не укладывается, прогон отменяется и повторяется; пока шаг не завершится, начавшая
  потребление группа стартует с `0` и перечитывает историю — то самое поведение до 0.22, которого шаг
  должен избегать. Для такой БД выполните проход миграции с отключённой доставкой
  (`MigrationSettings.AsBackgroundJob = false`) до того, как новые бинарники начнут обслуживать трафик.

### Что поменялось в коде

| Было | Стало |
|---|---|
| Именованный провайдер с ключом в конце | Передайте ключ первым аргументом в `AddSaOutboxUsingPostgreSql("orders", pg, outbox)`. Для провайдера по умолчанию опустите ключ. Пересоберите приложение. |
| Повторный вызов регистрации с тем же ключом | Второй активный провайдер вызывает `InvalidOperationException`. Для дополнительных настроек используйте `ConfigureSaOutboxPostgreSql`. |
| `Sa.Outbox.PostgreSql.Serialization.IOutboxMessageSerializer` | Используйте `Sa.Outbox.Serialization.IOutboxMessageSerializer`. Для общего сериализатора вызовите `AddSaOutbox(b => b.WithMessageSerializer<MySerializer>())`. |
| Получение сериализатора PostgreSQL без ключа | Вызовите `sp.GetRequiredKeyedService<IOutboxMessageSerializer>(OutboxScope.DefaultKey)` или передайте ключ провайдера. Проверьте формат уже сохранённых сообщений для остальных провайдеров. |
| Прежние transaction extensions | Передайте `PgOutboxPublishOptions.InTransaction(tx, traceId)` в параметр `options` метода `PublishAsync` или `PublishBatchAsync`. |
| `Commands.ErrorInfo`, `Services.LoadGroupResult`, `SqlBuilder.Setup` | Внутренние типы. Для чтения статусов используйте `IPgOutboxMessageTracker`. |
| `Sa.Outbox.PostgreSql.IdGen.IOutboxIdGenerator` | перенесён в `Sa.Outbox.IdGen.IOutboxIdGenerator`; обновите `using` и DI-регистрацию (сигнатура интерфейса не изменилась) |
| ошибка провайдера из `PublishBatchAsync` приходила своим исключением (`PostgresException`, `InvalidOperationException` guard-а БД) | оборачивается в `Sa.Outbox.Exceptions.OutboxPublishException`; исходная — `InnerException`, а `Sent`/`Items` описывают упавший чанк |

- **Свой генератор id**: реализуйте `Sa.Outbox.IdGen.IOutboxIdGenerator` и зарегистрируйте его в
  любом месте контейнера. Ядро добавляет дефолтный только если регистрации нет; регистрация после
  `AddSaOutbox` тоже выигрывает.
- **Обработка ошибок публикации**: разворачивайте `InnerException` там, где раньше ловился
  провайдерский тип. На пути с транзакцией `Sent` считает принятые сообщения, а не закоммиченные —
  откатывается вся транзакция.

## Миграция 0.17 → 0.18 (существующие развёртывания)

**Схема БД не меняется.** Таблицы, колонки, партиции, `__offset$` и курсор `msg_seq` те же;
`OutboxRentToken` живёт только в памяти. Миграция данных не требуется.

### Что поменялось в коде

| Было | Стало |
|---|---|
| `IOutboxBulkWriter`: 4 перегрузки, абстрактна legacy | один абстрактный `InsertBulk(batch, context, ct)`; legacy-перегрузки и `OutboxMessage<T>` удалены |
| `OutboxDeliveryMessage<T>(OutboxId, OutboxMessage<T>, DeliveryInfo)` | плоская запись `(OutboxId, PayloadId, Payload, PartInfo, DeliveryInfo, RentToken)` |
| `IOutboxPlugin` (закомментирован) | `AddOutboxProvider(descriptor, builder)` |
| — | `IOutboxProviderRegistry`, `IOutboxPublisherResolver`, `IOutboxHealth` |

- **Свой writer** (если был): реализуйте `InsertBulk(batch, context, ct)` и зарегистрируйте через
  `AddOutboxProvider(...).WithBulkWriter(sp => new MyWriter(...))`.
- **Свой консьюмер** продолжает работать: строковые ключи и строковые методы
  `IOutboxConsumerManager` сохранены.
- Штатные пакеты PG/Redis уже переведены на новые контракты — приложение, которое пользуется
  только `AddSaOutbox`/`AddSaOutboxUsingPostgreSql` и `IOutboxMessagePublisher`, правок не требует.

### Регистрация

- Default provider key остаётся `"outbox"`; для него сохранены unkeyed-алиасы:
  `IOutboxMessagePublisher`, `IOutboxProviderRegistry`, `PgOutboxSettings` (+ компоненты),
  `PgPollingSettings`, `IDatabase` (Redis), три storage-контракта. Старый код, резолвящий их без
  ключа, продолжает работать.
- Новый односрочный overload: `AddSaOutboxUsingPostgreSql(cfg, outbox)`, `scopeKey` пишется один раз.
- `WithOutboxSettings`/`WithPolling` — теперь действия **своего** провайдера; одна и та же
  регистрация не влияет на второй провайдер.

### Если добавляете второй PG-провайдер

1. Дайте ему **свою схему** (или свои имена таблиц): `WithOutboxSettings((_, s) => s.TableSettings.WithSchema("billing"))`.
2. Стартовая проверка `PgMultiProviderGuard` падает, если два провайдера указывают на одни и те же
   таблицы (иначе каждое сообщение доставлялось бы дважды), и на одном `(host, port, database)` с
   одинаковой схемой/таблицами.
3. Миграция партиций второго провайдера — его собственный job (создаст листья в своей схеме).
4. Consumer-группы с одинаковыми id у разных провайдеров теперь допустимы: менеджер и консьюмеры
   адресуются `(providerKey, groupId)`; строковые методы бросают ошибку неоднозначности.

### Если переводите существующий outbox на не-дефолтный key

- PG хранилище не меняется: те же схема/таблицы/курсоры, поэтому накопленные сообщения и offset'ы
  читаются как раньше.
- Data source становится keyed (`AddSaPostgreSqlDataSource(key, ...)`); заимствованный unkeyed
  `NpgsqlDataSource` по-прежнему находится через `PgDataSourceResolver`.
- Расписание и partitional-модуль переезжают под новый scope key.

### Откат

0.18 не пишет новую схему, поэтому откат на 0.17 безопасен. Единственный след — таблицы второго
провайдера, если он успел создать партиции; они просто останутся неиспользуемыми.

> Redis: перевод существующего провайдера на не-дефолтный ключ меняет префикс стримов
> (`sa:outbox` → `sa:outbox:{key}`). Задайте префикс явно через `WithOutboxSettings`, чтобы сохранить
> старые ключи.


## Требования

- **.NET 10.0** или выше
- **PostgreSQL 15+**
- Совместимо с **Native AOT**

## Лицензия

MIT
