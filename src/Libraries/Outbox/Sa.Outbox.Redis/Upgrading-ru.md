# Обновление приложения

[← Sa.Outbox.Redis](Readme-ru.md) · [English](Upgrading.md)

## Миграция на 0.23

Если известен родительский span, запись в Redis Stream содержит дополнительные поля
`s` (SpanId) и `f` (флаги трассировки). Старые записи читаются без миграции.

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

## Миграция 0.1 → 0.2

- **Данные в Redis не мигрируют.** Default key (`AddSaOutboxUsingRedis(cfg)`) использует прежний
  префикс `sa:outbox`; стримы, группы и PEL читаются как раньше.
- **Не-дефолтный provider key** получает суффикс `:{key}` (`sa:outbox:billing:...`), поэтому
  провайдеры на одной БД никогда не делят стримы. Суффикс добавляется после `WithOutboxSettings` и
  `WithConfiguration`; чтобы закрепить точный префикс, добавьте действие `Options`, которое
  выполняется последним: `Options(o => o.Configure(s => s.KeySettings.Prefix = "sa:outbox"))`.
- **Регистрация**: односрочная форма `AddSaOutboxUsingRedis(cfg, outbox, key)`; настройки и команды
  keyed, для default key сохранены unkeyed-алиасы (`IDatabase`, `RedisOutboxSettings`, паблишер).
- **Контракты 0.18**: у `IOutboxBulkWriter` один batch-метод, `OutboxDeliveryMessage<T>` — плоская
  запись с `RentToken` (см. [`Sa.Outbox/PlugServices/Readme-ru.md`](../Sa.Outbox/PlugServices/Readme-ru.md)).
