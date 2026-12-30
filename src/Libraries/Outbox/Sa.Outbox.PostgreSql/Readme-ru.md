# Sa.Outbox.PostgreSql

[FromConfiguration · WithPartitions · WithMetrics · IOutboxCursorManager](Operations.md)

[English](Readme.md)

Провайдер хранит исходящие сообщения в PostgreSQL. Чтобы заказ и событие записались вместе, передайте обеим операциям одну транзакцию. Для начала проверьте доставку отдельно.

**Для 0.23 нужна пустая схема PostgreSQL Outbox.** Провайдер не обновляет таблицы 0.22 на месте и не переносит сообщения, задачи или курсоры.

## Короткие инструкции

- [Подключение через appsettings.json](QuickConfig-ru.md)
- [Хранение и защита сообщений](Retention-ru.md)
- [Курсоры и отставание групп](Cursors-ru.md)
- [Метрики, профили и Sa.Otel](Signals-ru.md)

## Первый запуск

Для проверки используйте локальную тестовую БД на порту 5432. Из корня репозитория запустите PostgreSQL. Когда `pg_isready` покажет `accepting connections`, выполните последнюю команду.

```bash
docker compose -f src/Samples/docker-compose.yml up -d db
docker compose -f src/Samples/docker-compose.yml exec db pg_isready -U postgres
dotnet run --project src/Samples/PgOutbox.ConsoleApp
```

Проверьте записи обработчика в логе. Пример использует схему `test`. Для остановки нажмите Ctrl+C.

## В своём приложении

Укажите строку подключения в `OUTBOX_DB`. При настройках по умолчанию приложению нужны права на создание таблиц и партиций. Первая публикация дождётся готовности схемы.

```bash
dotnet add package Sa.Outbox.PostgreSql
dotnet add package Microsoft.Extensions.Hosting
```

Замените содержимое `Program.cs` и выполните `dotnet run`. В консоли появится `order-42`. Остановите приложение через Ctrl+C.

```csharp
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Sa.Outbox;
using Sa.Outbox.Delivery;
using Sa.Outbox.PostgreSql;
using Sa.Outbox.PostgreSql.Configuration;
using Sa.Outbox.Publication;

var builder = Host.CreateApplicationBuilder(args);
builder.Services.AddSaOutboxUsingPostgreSql(
    pg => pg.WithConnectionString(Environment.GetEnvironmentVariable("OUTBOX_DB")!),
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

> [!WARNING]
> В одной таблице сообщений для одного тенанта и раздела (part) короткие имена CLR-типов должны различаться. Маршрутизация использует `typeof(TMessage).Name`, поэтому `Billing.OrderCreated` и `Warehouse.OrderCreated` совпадают, как и варианты одного generic-типа с разными аргументами. Для изоляции используйте разные таблицы или разные значения part. Одних только разных групп потребителей недостаточно.

## Оглавление

- [Обработчики Run, DI и пачки](../Sa.Outbox/Configuration/Handlers-ru.md)
- [Справочник параметров](Configuration/Readme-ru.md)
- [DI и группы обработчиков](Setup/Readme-ru.md)
- [Полный пример с Host и обработчиком](Registration-ru.md)
- [Публикация в транзакции приложения](Publishing-ru.md)
- [Гарантии доставки и подтверждения](Delivery-ru.md)
- [Поиск сообщений и диагностика задержек](Tracking-ru.md)
- [Повторная доставка и метрики очереди](Recovery-ru.md)
- [Таблицы и партиции](Storage-ru.md)
- [Миграция на новую версию](Upgrading-ru.md)

## Лицензия

MIT

## PublishBatchDetailedAsync

При собственной транзакции каждый блок записывается через `COPY`. При временных
ошибках БД автоматические повторы возможны только до отправки `COMMIT`.
При потере ответа `PublishAsync` и `PublishBatchAsync` передают исключение
вызывающему коду, а `PublishBatchDetailedAsync` возвращает `Unknown` для блока. Проверяйте запись перед повтором.
При ошибке сериализации предыдущие строки блока откатываются, ошибочный вход получает
`InvalidInput`, последующие — `NotAttempted`.

При `PgOutboxPublishOptions.InTransaction(tx)` статус `Accepted` означает, что
`COPY` завершился в транзакции вызывающей стороны. Окончательный результат зависит
от её `CommitAsync` или `RollbackAsync`. Проверяйте отчёт до фиксации. После ошибки
`COPY` откатите транзакцию. Потеря подтверждения самого `COPY` может дать `Unknown`.
