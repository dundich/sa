# Реализация своего провайдера

[← Sa.Outbox](Readme-ru.md) · [English](ProviderContract.md)

## Требования к провайдерам

Провайдер должен реализовать три ключевых интерфейса:

| Интерфейс | Назначение |
|-----------|-----------|
| `IOutboxBulkWriter` | Массовая вставка сообщений в БД |
| `IOutboxDeliveryManager` | Блокировки и диспетчеризация сообщений |
| `IOutboxTenantDetector` | Источник ID арендатора (опционален; базовый контракт — `ITenantSource`) |

### Регистрация и валидация на старте

Пакет-провайдер регистрирует три контракта одним вызовом, который заодно объявляет идентичность,
возможности и проверяет установку на старте:

```csharp
services.AddOutboxProvider(
    new OutboxProviderDescriptor(
        "PostgreSql",
        OutboxProviderCapabilities.PublishContext
        | OutboxProviderCapabilities.TenantDetection
        | OutboxProviderCapabilities.LockExtension
        | OutboxProviderCapabilities.Postponement),
    provider => provider
        .WithBulkWriter<OutboxBulkWriter>()
        .WithDeliveryManager<OutboxDeliveryManager>()
        .WithTenantDetector<OutboxTenantDetector>());
```

`AddOutboxProvider` отвергает второго провайдера с другим именем и провайдера без bulk-writer'а;
построение `IOutboxProviderRegistry` отвергает отсутствие delivery-manager'а при наличии групп и
отсутствие детектора при заявленной capability `TenantDetection`. Провайдер пишется в лог один раз
на старте. Полный контракт — в [`PlugServices/Readme-ru.md`](PlugServices/Readme-ru.md).

> **Владение контекстами.** Память `messages`, переданная в `IBatchConsumer<T>.ConsumeAsync`, и все контексты
> в ней принадлежат пайплайну на время вызова. После сохранения статусов контексты
> переиспользуются, поэтому потребитель не должен хранить их (или payload, полученный через них)
> после завершения возвращённой задачи. `OutboxPartInfo`, `OutboxTaskDeliveryInfo`,
> `OutboxRentToken` и `OutboxDeliveryMessage<T>` — это `readonly record struct`.
>
> **Форма для провайдеров (0.18).** У `IOutboxBulkWriter` ровно один абстрактный метод — batch с
> общей part-информацией и без обёрток на сообщение; прежние per-message перегрузки удалены.
> `OutboxDeliveryMessage<T>` — плоская запись (`PayloadId`, `Payload`, `PartInfo`, `DeliveryInfo`,
> `TraceId`) с явным `RentToken`, который провайдер получает обратно в `IOutboxContext.RentToken`.
> Подробности и миграция — в [`PlugServices/Readme-ru.md`](PlugServices/Readme-ru.md).

### Как сохранить payload после вызова

Забирайте сам объект payload, а не контекст:

```csharp
public async ValueTask Consume(
    OutboxConsumerSettings settings,
    OutboxMessageFilter filter,
    ReadOnlyMemory<IOutboxContextOperations<OrderCreated>> messages,
    CancellationToken ct)
{
    var owned = new List<OrderCreated>(messages.Length);

    foreach (IOutboxContextOperations<OrderCreated> message in messages.Span)
    {
        // Ссылка (или значение, если TMessage — struct) с этого момента принадлежит вам.
        owned.Add(message.Payload);
        message.Ok();
    }

    // После возврата из Consume контексты переиспользуются; `owned` — нет.
    await _inbox.SaveAsync(owned, ct);
}
```

Если `TMessage` mutable или кастомный `IOutboxMessageSerializer` может вернуть pooled/reused
буфер, клонируйте данные прямо внутри `Consume`, а не храните ссылку:

```csharp
byte[] owned = JsonSerializer.SerializeToUtf8Bytes(message.Payload);
```

Не храните сам `IOutboxContextOperations<T>` (или срез `messages`) в поле, статической
коллекции, фоновой задаче или logging-scope.

## Подробные результаты записи

Для `PublishBatchDetailedAsync` реализуйте `IOutboxBulkWriter.InsertBulkDetailedAsync`.
Верните массив `OutboxWriteResult[]` ровно по одному элементу на позицию блока
в исходном порядке. Не группируйте ответы по `PayloadId` или `TraceId`, они могут
совпадать. Заполняйте `Reason` только у `Rejected`. Передавайте исходное исключение
в `Error` для `Rejected` и `Unknown`. У `Accepted` оба поля должны быть пустыми.

Если метод не переопределён, стандартная реализация вызывает `InsertBulk` один раз.
Совпадение числа записей с размером блока даёт `Accepted`. Иное число, неверный
формат отчёта или сбой хранилища без надёжной детализации дают `Unknown` всему блоку.
Автоматического повтора или перехода на одиночные записи нет. Для собственной
реализации `IOutboxMessagePublisher` требуется реализовать подробный метод явно.
