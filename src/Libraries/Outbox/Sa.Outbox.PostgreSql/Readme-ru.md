# Sa.Outbox.PostgreSql

[English](Readme.md)

Провайдер хранит исходящие сообщения в PostgreSQL. Чтобы заказ и событие записались вместе, передайте обеим операциям одну транзакцию. Для начала проверьте доставку отдельно.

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
        .WithDeliveries(groups => groups.AddDeliveryScoped<OrderConsumer, OrderCreated>(
            "print", (_, group) => group
                .WithMaxBatchSize(1)
                .WithNoBatchingWindow()
                .WithInterval(TimeSpan.FromSeconds(1))
                .StartImmediately())));

using var host = builder.Build();
var publisher = host.Services.GetRequiredService<IOutboxMessagePublisher>();
await publisher.PublishAsync(new OrderCreated("order-42"), tenantId: 1);
await host.RunAsync();

public sealed record OrderCreated(string Id);

public sealed class OrderConsumer : IConsumer<OrderCreated>
{
    public ValueTask ConsumeAsync(OutboxConsumerSettings settings, OutboxMessageFilter filter,
        ReadOnlyMemory<IOutboxContextOperations<OrderCreated>> messages, CancellationToken ct)
    {
        foreach (var message in messages.Span)
        {
            Console.WriteLine(message.Payload.Id);
            message.Ok();
        }
        return ValueTask.CompletedTask;
    }
}
```

`PublishAsync` сообщает, что провайдер принял сообщение. Вызывайте `Ok()` после успешной обработки. При повторной доставке обработчик должен безопасно принять то же сообщение ещё раз.

Для Native AOT передайте сериализатор с генерацией кода через `WithMessageSerializer`.

> [!WARNING]
> В одной таблице сообщений для одного тенанта и раздела (part) короткие имена CLR-типов должны различаться. Маршрутизация использует `typeof(TMessage).Name`, поэтому `Billing.OrderCreated` и `Warehouse.OrderCreated` совпадают, как и варианты одного generic-типа с разными аргументами. Для изоляции используйте разные таблицы или разные значения part. Одних только разных групп потребителей недостаточно.

## Оглавление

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
