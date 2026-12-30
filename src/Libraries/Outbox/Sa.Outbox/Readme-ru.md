# Sa.Outbox

[English](Readme.md)

Опубликуйте сообщение, а обработку передайте фоновому заданию. Для первой проверки достаточно памяти процесса. При перезапуске эта очередь исчезнет.

## Первый запуск

Из корня репозитория с .NET SDK 10 и 11

```bash
dotnet run --project src/Samples/InMemoryOutbox.ConsoleApp
```

Обработчик подтвердит четыре сообщения от двух тенантов. Программа выведет `All messages delivered` и завершится.

## В своём приложении

Для нового консольного проекта .NET 10 установите `Sa.Outbox` и `Microsoft.Extensions.Hosting`.

```bash
dotnet add package Sa.Outbox
dotnet add package Microsoft.Extensions.Hosting
```

Замените содержимое `Program.cs` и выполните `dotnet run`. В консоли появится `order-42`. Остановите приложение через Ctrl+C.

```csharp
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Sa.Outbox;
using Sa.Outbox.Delivery;
using Sa.Outbox.InMemory;
using Sa.Outbox.Publication;

var builder = Host.CreateApplicationBuilder(args);
builder.Services.AddSaOutboxUsingInMemory(
    configure: options => options.Capacity = 1000,
    configureOutbox: outbox => outbox
        .WithTenants((_, tenants) => tenants.WithTenantIds(1))
        .WithMetadata((_, types) => types.AddMetadata<OrderCreated>("orders", m => m.Id))
        .WithDeliveries(groups => groups.AddConsumer<OrderCreated>("print")
            .WithInterval(TimeSpan.FromSeconds(1))
            .StartImmediately()
            .Run(static (message, ct) =>
            {
                Console.WriteLine(message.Id);
                return ValueTask.CompletedTask;
            })));

using var host = builder.Build();
var publisher = host.Services.GetRequiredService<IOutboxMessagePublisher>();
await publisher.PublishAsync(new OrderCreated("order-42"), tenantId: 1);
await host.RunAsync();

public sealed record OrderCreated(string Id);
```

`PublishAsync` сообщает, что провайдер принял сообщение. Outbox подтверждает сообщение после успешного завершения обработчика. Обычное исключение приводит к повтору, пока остаются попытки. При повторной доставке обработчик должен безопасно принять то же сообщение ещё раз.

Для Native AOT передайте сериализатор с генерацией кода через `WithMessageSerializer`.

## Архитектура доставки

Ручное чтение через `AddReader` и фоновая доставка через `AddConsumer` или `AddBatchConsumer` используют один механизм аренды. Ниже показан путь непустого батча до подтверждения.

```text
             Ручное чтение                          Фоновая доставка
                                                DeliveryJob.ExecuteAsync
                                                           ↓
       IOutboxReader<T>.ReadAsync          DeliveryProcessor.ProcessMessages
                   ↓                                       ↓
     OutboxReader<T>.ReadCoreAsync           DeliveryTenant.ProcessInTenant
                   └───────────────────┬───────────────────┘
                                       ↓
                         DeliveryBatchReader.ReadAsync
                    IDeliveryBatcher.CalculateBatchSizeAsync
                      IOutboxDeliveryManager.RentDelivery
                                       ↓
                                DeliveryBatch<T>
                   ┌───────────────────┴───────────────────┐
                   ↓                                       ↓
        IOutboxBatch<T>.Messages                DeliveryCourier.Deliver
                   ↓                                       ↓
             Код приложения               DeliveryLifetimeInvoker.ConsumeInScope
                                                           ↓
                                            IConsumer<T> / IBatchConsumer<T>
                   ↓                                       ↓
        IOutboxBatch<T>.AckAsync          DeliveryBatch<T>.FinishScheduledAsync
                   └───────────────────┬───────────────────┘
                                       ↓
                          DeliveryBatch<T>.FinishAsync
                     IOutboxDeliveryManager.ReturnDelivery
                                       ↓
                         PostgreSQL / Redis / InMemory
```

Пока идёт обработка и запись статусов, `DeliveryBatch` продлевает аренду через `IBatchLeaseRenewer.RenewBatchAsync` или `IOutboxDeliveryManager.ExtendDeliveryAsync`. В ручном режиме приложение следит за `LeaseToken` и вызывает `AckAsync`. В фоновом режиме этим управляет `DeliveryTenant`.

Если батч закрыт без подтверждения, `ReturnDelivery` не вызывается. После остановки продления аренды провайдер освобождает локальные данные через `DiscardDelivery`, а контексты и буфер возвращаются в пул. [Подробнее о доставке](Delivery/Readme-ru.md).

## Ручное чтение батчами

Зарегистрируйте группу в конфигурации провайдера. У неё нет фонового обработчика, а окно накопления по умолчанию равно нулю.

```csharp
.WithDeliveries(groups => groups.AddReader<OrderCreated>("billing"))
```

Вызывайте чтение из своего цикла. Для нескольких групп одного типа или именованного провайдера используйте `GetRequiredKeyedService<IOutboxReader<OrderCreated>>(new OutboxGroupKey(providerKey, "billing"))`.

```csharp
var reader = host.Services.GetRequiredService<IOutboxReader<OrderCreated>>();
await using var batch = await reader.ReadAsync(tenantId: 1, batchSize: 4096, cancellationToken: ct);
foreach (var message in batch.Messages.Span)
{
    ct.ThrowIfCancellationRequested();
    batch.LeaseToken.ThrowIfCancellationRequested();
    Console.WriteLine(message.Payload.Id);
}
await batch.AckAsync(ct);
```

- Без `batchSize` действует максимум группы. Явный размер переопределяет его на один вызов. При пустой очереди или паузе группы вернётся пустой батч. В таком случае сделайте паузу перед следующим опросом.
- Токен чтения действует до получения батча. Батч автоматически продлевает аренду. При отмене `LeaseToken` прекратите обработку. В ACK передавайте токен приложения.
- `AckAsync` сохраняет явные результаты, включая `Postpone` и `Warn`, и отмечает остальные сообщения успешными. Вызывайте ACK только после обработки всего батча. Освобождение без ACK останавливает продление, и после истечения аренды сообщения можно получить снова.
- Память и контексты доступны до начала ACK или освобождения батча. У непустого батча одна попытка ACK. Потеря аренды или частичная запись вызывают исключение. Часть результатов уже могла сохраниться, поэтому обработка должна быть идемпотентной.

## Результат публикации каждого сообщения

Используйте `PublishBatchDetailedAsync`, когда нужно сопоставить отказ с конкретным входом.
Если достаточно количества принятых сообщений, используйте `PublishBatchAsync`.
В примере `ct` — токен вызывающей стороны.

```csharp
OrderCreated[] messages = [new("order-42"), new("order-43")];
var results = await publisher.PublishBatchDetailedAsync(messages, tenantId: 1, cancellationToken: ct);

foreach (var row in results)
{
    if (row.Status == OutboxPublishStatus.Accepted) continue;
    Console.WriteLine($"{row.InputIndex} {row.Input.Id} {row.Status} {row.Reason} {row.Error?.Message}");
}

var skipped = results
    .Where(row => row.Reason == OutboxRejectionReason.NotAttempted)
    .Select(row => row.Input)
    .ToArray();
```

| Status | Reason | Что произошло |
|---|---|---|
| `Accepted` | `null` | Хранилище подтвердило запись. Внешнюю транзакцию ещё нужно зафиксировать |
| `Rejected` | `InvalidInput` | Для этого входа не удалось определить тенанта, получить метаданные или сериализовать данные |
| `Rejected` | `StorageRejected` | Хранилище отказало в записи либо запись отменена вместе с блоком |
| `Rejected` | `NotAttempted` | До записи этого сообщения не дошли |
| `Unknown` | `null` | Сообщение могло сохраниться. Перед повтором проверьте запись или обеспечьте идемпотентность |

Метод возвращает `OutboxPublishResult<TMessage>[]` в порядке перечисления входов.
`InputIndex` начинается с нуля, `Input` содержит исходный объект или значение. Даже два
вхождения одного объекта имеют разные индексы. `TenantId`, `PayloadId` и `TraceId`
заполняются по мере подготовки. До этого идентификаторы могут быть `null` или `Guid.Empty`.
Для диагностики используйте `Error`, для автоматических решений — `Status` и `Reason`.

Вместо фиксированного тенанта можно передать `m => m.TenantId`. Для `IOutboxPublishable`
достаточно `publisher.PublishBatchDetailedAsync(messages, ct)`. Тенанты определяются
до записи и обрабатываются в порядке первого появления. Внутри тенанта сохраняется
порядок сообщений. После первого неуспешного блока размером до `MaxBatchSize` новые
блоки не отправляются. Ранее принятые блоки автоматически не откатываются.

Отмена вызывает `OperationCanceledException`, частичный отчёт не возвращается.
Подтверждённые записи могут сохраниться. Неподдерживаемый контекст и ошибки аргументов
вызова остаются исключениями. Приём в Outbox не означает, что обработчик уже выполнился.

## Оглавление

- [Обработчики Run, DI и пачки](Configuration/Handlers-ru.md)
- [Как выбрать хранилище](Providers-ru.md)
- [Хранение в памяти](InMemory/Readme-ru.md)
- [PostgreSQL](../Sa.Outbox.PostgreSql/Readme-ru.md)
- [Redis Streams](../Sa.Outbox.Redis/Readme-ru.md)
- [Настройка обработчиков](Configuration/Readme-ru.md)
- [HTTP и трассировка](Configuration/Tracing-ru.md)
- [Доставка и коды результата](Delivery-ru.md)
- [Метрики и настройка доставки](Monitoring-ru.md)
- [Реализация своего провайдера](ProviderContract-ru.md)
- [Миграция на 0.23](Upgrading-ru.md)

## PostgreSQL на практике

[Подключение через appsettings.json](../Sa.Outbox.PostgreSql/QuickConfig-ru.md) · [Хранение и защита сообщений](../Sa.Outbox.PostgreSql/Retention-ru.md) · [Курсоры и отставание групп](../Sa.Outbox.PostgreSql/Cursors-ru.md) · [Метрики, профили и Sa.Otel](../Sa.Outbox.PostgreSql/Signals-ru.md)

## Провайдеры хранилища

`OutboxProviderContext` возвращает маршруты и действующий механизм автоматического определения тенантов.
Пустой список маршрутов возможен при неполной регистрации. По нему нельзя делать вывод о безопасности очистки.
`IOutboxConsumerGroupCatalog` предоставляет настройки по провайдеру и группе. Реализуйте `IBatchLeaseRenewer`,
если хранилище умеет считать продлённые блокировки конкретной пачки.

При создании провайдера вызовите `OutboxProviderMetrics.Resolve(services, key)`. При отсутствии телеметрии
метод вернёт null. При необходимости зарегистрируйте `OutboxMetricPolicy` и `IOutboxSampler` как singleton
под тем же ключом. Не меняйте опубликованный снимок метрик во время сбора. При использовании
`AddSaOutboxProviderTelemetry` настройки общей телеметрии должны совпадать у всех провайдеров.

## Лицензия

MIT

## Время публикации

Для прямого IOutboxBulkWriter используйте OutboxWriteTarget вместо OutboxPartInfo в пакете. Дату назначает провайдер при каждом вызове через доверенный TimeProvider, включая повторную отправку готового пакета. Для тестов можно заменить часы. Дату бизнес-события храните в payload. Прямые записи в БД обходят контракт.
