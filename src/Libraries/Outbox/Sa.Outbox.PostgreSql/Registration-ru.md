# Полный пример с Host и обработчиком

[← Sa.Outbox.PostgreSql](Readme-ru.md) · [English](Registration.md)

## Регистрация группы обработчиков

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
                .WithMetadata((_, types) => types.AddMetadata<OrderCreated>("orders", m => m.PayloadId))
                .WithDeliveries(b => b
                    .AddBatchConsumer<OrderConsumer, OrderCreated>((_, s) =>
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

public sealed class OrderConsumer : IBatchConsumer<OrderCreated>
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

## Настройка

Пошаговая настройка — тенанты, регистрация консьюмеров, подключение, сериализация, обработка
«ядовитых» сообщений, таблицы и ручной запуск задач — в отдельном документе: [Setup/Readme-ru.md](Setup/Readme-ru.md).
