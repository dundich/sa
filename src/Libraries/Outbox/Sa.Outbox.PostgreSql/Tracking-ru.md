# Поиск сообщений и диагностика задержек

[← Sa.Outbox.PostgreSql](Readme-ru.md) · [English](Tracking.md)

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
    Console.WriteLine($"seq={trace.MsgSeq} loaded={trace.IsLoaded}");

    foreach (PgOutboxDeliveryState delivery in trace.Deliveries)   // по записи на каждую сохранившуюся задачу
    {
        Console.WriteLine(
            $"  {delivery.ConsumerGroup} task={delivery.TaskId} parent={delivery.ParentTaskId} " +
            $"{delivery.StatusCode} attempt={delivery.Attempt} " +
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

`GetByTraceIdAsync` возвращает в порядке публикации все сообщения с указанным непустым Trace ID.
Один запрос или пакет может присвоить общий ID нескольким сообщениям. Каждая сохранившаяся
задача занимает одну строку в лимите `TrackingLimits.MaxRows`, сообщение без задач тоже занимает
одну строку. При превышении лимита метод выдаёт ошибку. Для больших трейсов используйте
постраничный поиск задач через `SearchAsync` с `PgOutboxTaskQuery.TraceId`.

`Deliveries` содержит состояние каждой сохранившейся задачи. Записи отсортированы по ID группы.
Ручной перезапуск создаёт новую задачу в той же группе. Задачу можно найти по `TaskId`,
а её непосредственного предшественника по `ParentTaskId`. Очистка могла уже удалить предшественника.
ID группы может повторяться, и порядок записей внутри группы не определяет, какая задача выполнялась последней.

Что означает результат:

| Поле | Смысл |
|---|---|
| `Deliveries` пуст | ни одна группа ещё не забирала сообщение или очистка уже удалила все задачи |
| `StatusCode` + `StatusMessage` | последний статус от потребителя (`Pending` = загружено, но не арендовано) |
| `Attempt` | `delivery_attempt`; `Postpone` намеренно его не увеличивает |
| `LockExpiresOn` | когда задача снова станет доступна; `null` — аренды ещё не было |
| `IsStuck` | `Processing` с истёкшей арендой — упавший воркер, а не ошибка |
| `IsTerminal` | эта задача завершена независимо от состояния повторных задач |
| `ErrorType` / `ErrorMessage` | строка `__error$`; `Warn` её не пишет |
| `GetHistoryAsync` | все завершённые попытки, от старых к новым — единственный взгляд «как менялось» |

Для страницы сообщений, здоровья очереди и саппорта:

```csharp
IReadOnlyList<PgOutboxMessageTrace> page = await tracker.GetManyAsync(orderIds, tenantId: 1, cancellationToken: ct);
IReadOnlyList<PgOutboxStatusCount> counts = await tracker.CountAsync(
    tenantId: 1, consumerGroup: "orders_group", cancellationToken: ct);
if (page.Count > 0)
{
    long msgSeq = page[0].MsgSeq;
    PgOutboxMessageTrace? current = await tracker.GetBySequenceAsync(msgSeq, tenantId: 1, cancellationToken: ct);
    PgOutboxMessagePayload? stored = await tracker.GetPayloadAsync(msgSeq, tenantId: 1, cancellationToken: ct);
}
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

`trace.Stage` учитывает все сохранившиеся задачи. Пока видна хотя бы одна задача с окончательной
ошибкой, статус остаётся `Failed` даже после успешного перезапуска. Если ошибок нет, незавершённые
задачи дают статус `InFlight`, а завершённые — `Settled`. Пустому списку соответствует `NotLoaded`.
Чтобы найти группы без видимых задач, сравните результат с реестром хранилища.

```csharp
IReadOnlyList<PgOutboxConsumerGroup> groups = await tracker.GetConsumerGroupsAsync(tenantId: 1, ct);
IReadOnlyList<string> missing = trace.GetMissingGroups(groups.Select(g => g.ConsumerGroup));
```

`__offset$.group_offset_seq` показывает, докуда каждая группа дочитала: если `msg_seq` сообщения
больше offset группы, этой группе сообщение ещё даже не передавалось. У зарегистрированной, но так
и не запущенной группы строки offset нет вовсе.
