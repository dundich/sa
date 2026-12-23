# Переход на 0.23

[← Sa.Outbox](Readme-ru.md) · [English](Upgrading.md)

## Миграция на 0.23

### Обработчики и DI

Чтобы сохранить пакетную обработку, оставьте прежние идентификаторы групп и тело `ConsumeAsync`. Замените три имени.

| До 0.23 | С 0.23 |
|---|---|
| `IConsumer<T>` | `IBatchConsumer<T>` |
| `AddDeliveryScoped` | `AddBatchConsumer` |
| `AddDelivery` | `AddBatchConsumerSingleton` |

Для обработки по одному сообщению выберите [новый контракт и время жизни](Configuration/Readme-ru.md). Пересоберите приложения и библиотеки с обработчиками.

### Трассировка и публикация

При публикации из ASP.NET Core Outbox автоматически берёт W3C TraceId из текущей Activity.
Если итоговый TraceId совпадает с активным, провайдер сохраняет SpanId и флаги Activity
публикации или окружающей Activity.
Для `IConsumer<T>` при любом размере выборки и для `IBatchConsumer<T>` с `WithMaxBatchSize(1)` Outbox автоматически открывает Activity на время `ConsumeAsync`.
Если вы уже вызываете `StartConsume` вручную, уберите вызов или задайте
`AutoStartConsumerSpan = false`, чтобы не получить два спана на сообщение.
Для `IBatchConsumer<T>` с `MaxBatchSize > 1` вызывайте `using var span = telemetry.StartConsume(message);` в цикле.
Для передачи TraceId в `HttpClient` и повторный `PublishAsync` без слушателя включите
`services.AddOutboxTelemetry(o => o.PropagateWithoutListener = true);`.
Для старых записей и при несовпадении TraceId используется условный родитель в том же трейсе.
Outbox не переносит `tracestate` и baggage.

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
