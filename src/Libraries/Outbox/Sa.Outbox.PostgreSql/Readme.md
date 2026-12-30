# Sa.Outbox.PostgreSql

[FromConfiguration · WithPartitions · WithMetrics · IOutboxCursorManager](Operations.md)

[Русский](Readme-ru.md)

Store outgoing messages in PostgreSQL. To commit an order and its event together, pass the same transaction to both writes. The example below tests delivery independently.

**0.23 requires an empty PostgreSQL Outbox schema.** The provider does not upgrade 0.22 tables in place or transfer messages, tasks or offsets.

## Short guides

- [Connect via appsettings.json](QuickConfig.md)
- [Retention and delivery guards](Retention.md)
- [Cursor lag by group](Cursors.md)
- [Metric profiles and Sa.Otel](Signals.md)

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

> [!WARNING]
> Types sharing a message table, tenant and part must have distinct CLR short names. Routing uses `typeof(TMessage).Name`, so `Billing.OrderCreated` and `Warehouse.OrderCreated` collide, as do closed variants of the same generic type. Use separate tables or distinct message parts to isolate them. Separate consumer groups alone do not isolate types.

## Guides

[Browse the guides on GitHub](https://github.com/dundich/Sa/tree/main/src/Libraries/Outbox/Sa.Outbox.PostgreSql)

- [Run handlers, DI and batches](../Sa.Outbox/Configuration/Handlers.md)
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

## PublishBatchDetailedAsync

Each provider-owned transaction writes a chunk via `COPY`. Both APIs retry
transient database failures only before issuing `COMMIT`. If its reply is lost,
`PublishAsync` and `PublishBatchAsync` propagate the exception and
`PublishBatchDetailedAsync` reports `Unknown` for the chunk. Verify before retrying. On serialization failure earlier rows in that chunk
roll back, the bad input gets `InvalidInput` and later inputs get `NotAttempted`.

With `PgOutboxPublishOptions.InTransaction(tx)`, `Accepted` means that `COPY` completed
inside the caller's transaction. The caller decides the final outcome through
`CommitAsync` or `RollbackAsync`. Inspect the report before committing. Roll back after
a failed `COPY`. Loss of the `COPY` acknowledgement itself can produce `Unknown`.
