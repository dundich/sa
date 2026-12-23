# Sa.Outbox

[English](Readme.md)

Опубликуйте сообщение, а обработку передайте фоновому заданию. Для первой проверки достаточно памяти процесса. При перезапуске эта очередь исчезнет.

## Первый запуск

Из корня репозитория с .NET 10 SDK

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

## Оглавление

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

## Лицензия

MIT
