# Full host and consumer example

[← Sa.Outbox.PostgreSql](Readme.md) · [Русский](Registration-ru.md)

## Register a consumer group

Set the connection string and register message metadata before publishing.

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

// PublishBatchAsync a message
var publisher = host.Services.GetRequiredService<IOutboxMessagePublisher>();
await publisher.PublishBatchAsync([
    new OrderCreated("order-42", "Premium Widget"),
    new OrderCreated("order-43", "Standard Gadget")
], tenantId: 1);

// Run (consumers will pick up messages automatically)
await host.RunAsync();


// ─── Your types ────────────────────────────────────────────────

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
            msg.Ok();   // ← mark success
        }

        return ValueTask.CompletedTask;
    }
}
```

That's it. The library handles:
- Table creation & partitioning
- BINARY COPY bulk insertion
- Concurrent consumption via `SKIP LOCKED`
- Retry / postpone / error workflows
- Automatic cleanup of old partitions
- Self-bootstrapping of consumer settings into `IOutboxConsumerManager`

## Setup

Step-by-step setup — tenants, consumer registration, connection, serialization, poison handling,
table settings and manual job runs — in a separate document: [Setup/Readme.md](Setup/Readme.md).
