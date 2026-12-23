# Sa.Outbox.PostgreSql

[Русский](Readme-ru.md)

Store outgoing messages in PostgreSQL. To commit an order and its event together, pass the same transaction to both writes. The example below tests delivery independently.

## First run

Use a disposable local database on port 5432. Run from the repository root and wait for `pg_isready` to report `accepting connections` before the last command.

```bash
docker compose -f src/Samples/docker-compose.yml up -d db
docker compose -f src/Samples/docker-compose.yml exec db pg_isready -U postgres
dotnet run --project src/Samples/PgOutbox.ConsoleApp
```

Check the consumer logs. The sample uses the `test` schema. Stop the app with Ctrl+C.

## In your application

Set `OUTBOX_DB` to a PostgreSQL connection string. The default setup needs permission to create tables and partitions. The first publish waits for the schema.

```bash
dotnet add package Sa.Outbox.PostgreSql
dotnet add package Microsoft.Extensions.Hosting
```

Replace `Program.cs` and run `dotnet run`. Expect `order-42` in the console. Stop the host with Ctrl+C.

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

`PublishAsync` reports acceptance by the provider. Call `Ok()` only after processing succeeds. A retry can deliver the same message again, so make the handler idempotent.

For Native AOT, register a source-generated serializer with `WithMessageSerializer`.

> [!WARNING]
> Types sharing a message table, tenant and part must have distinct CLR short names. Routing uses `typeof(TMessage).Name`, so `Billing.OrderCreated` and `Warehouse.OrderCreated` collide, as do closed variants of the same generic type. Use separate tables or distinct message parts to isolate them. Separate consumer groups alone do not isolate types.

## Guides

[Browse the guides on GitHub](https://github.com/dundich/Sa/tree/main/src/Libraries/Outbox/Sa.Outbox.PostgreSql)

- [Settings reference](Configuration/Readme.md)
- [DI and consumer groups](Setup/Readme.md)
- [Full host and consumer example](Registration.md)
- [Publish in a business transaction](Publishing.md)
- [Delivery guarantees and acknowledgements](Delivery.md)
- [Find messages and diagnose delays](Tracking.md)
- [Requeue messages and monitor backlog](Recovery.md)
- [Tables and partitions](Storage.md)
- [Version migration](Upgrading.md)

## License

MIT
