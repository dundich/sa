# Sa.Outbox.Redis

[Русский](Readme-ru.md)

Deliver messages through Redis Streams. Each group maintains its own pending entries. A write to Redis cannot join a PostgreSQL transaction.

## First run

Use a local Redis instance with Streams support on `localhost:6379`. In a .NET 10 console project run the commands below.

```bash
dotnet add package Sa.Outbox.Redis
dotnet add package Microsoft.Extensions.Hosting
```

Replace `Program.cs` and run `dotnet run`. Expect `order-42` in the console. Stop the host with Ctrl+C.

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

`PublishAsync` reports acceptance by the provider. Outbox acknowledges a successful handler call and retries ordinary failures while attempts remain. A retry can deliver the same message again, so make the handler idempotent.

For Native AOT, register a source-generated serializer with `WithMessageSerializer`.

## Guides

[Browse the guides on GitHub](https://github.com/dundich/Sa/tree/main/src/Libraries/Outbox/Sa.Outbox.Redis)

- [Run handlers, DI and batches](../Sa.Outbox/Configuration/Handlers.md)
- [Settings reference](Configuration/Readme.md)
- [Connect Redis and isolate providers](Connection.md)
- [Stream keys, publishing and limitations](Streams.md)
- [Claim pending entries and retry](Delivery.md)
- [Upgrade existing consumers](Upgrading.md)

## PublishBatchDetailedAsync

The provider checks every pipelined `XADD`. An acknowledged command gives `Accepted`,
a server refusal gives `Rejected / StorageRejected`, and a lost reply gives `Unknown`.
A tenant registration failure before dispatch gives `Rejected / NotAttempted` for all
inputs in the chunk. Retrying `Unknown` can duplicate messages.
