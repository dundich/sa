# Sa.Outbox.Redis

[English](Readme.md)

Сообщения хранятся в Redis Streams. У каждой группы свой список неподтверждённых записей. Запись в Redis нельзя включить в транзакцию PostgreSQL.

## Первый запуск

Для проверки нужен локальный Redis с поддержкой Streams на `localhost:6379`. В консольном проекте .NET 10 установите пакеты.

```bash
dotnet add package Sa.Outbox.Redis
dotnet add package Microsoft.Extensions.Hosting
```

Замените содержимое `Program.cs` и выполните `dotnet run`. В консоли появится `order-42`. Остановите приложение через Ctrl+C.

```csharp
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Sa.Outbox;
using Sa.Outbox.Delivery;
using Sa.Outbox.Redis;
using Sa.Outbox.Publication;

var builder = Host.CreateApplicationBuilder(args);
builder.Services.AddSaOutboxUsingRedis(
    redis => redis.WithConnectionString("localhost:6379"),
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

- [Справочник параметров](Configuration/Readme-ru.md)
- [Подключение Redis и несколько провайдеров](Connection-ru.md)
- [Ключи, запись и ограничения](Streams-ru.md)
- [Получение сообщений и повторы](Delivery-ru.md)
- [Миграция на новую версию](Upgrading-ru.md)
