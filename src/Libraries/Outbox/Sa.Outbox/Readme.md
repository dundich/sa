# Sa.Outbox

[Русский](Readme-ru.md)

Publish a message now and let a consumer process it later. Start in memory to see the full round trip without a database. The queue is lost when the process exits.

## First run

From the repository root with the .NET 10 and 11 SDKs

```bash
dotnet run --project src/Samples/InMemoryOutbox.ConsoleApp
```

The consumer acknowledges four messages from two tenants. The program prints `All messages delivered` and exits.

## In your application

For a new .NET 10 console project, install `Sa.Outbox` and `Microsoft.Extensions.Hosting`.

```bash
dotnet add package Sa.Outbox
dotnet add package Microsoft.Extensions.Hosting
```

Replace `Program.cs` and run `dotnet run`. Expect `order-42` in the console. Stop the host with Ctrl+C.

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

`PublishAsync` reports acceptance by the provider. Outbox acknowledges a successful handler call and retries ordinary failures while attempts remain. A retry can deliver the same message again, so make the handler idempotent.

For Native AOT, register a source-generated serializer with `WithMessageSerializer`.

## Guides

[Browse the guides on GitHub](https://github.com/dundich/Sa/tree/main/src/Libraries/Outbox/Sa.Outbox)

- [Run handlers, DI and batches](Configuration/Handlers.md)
- [Compare storage providers](Providers.md)
- [In-memory provider](InMemory/Readme.md)
- [PostgreSQL](../Sa.Outbox.PostgreSql/Readme.md)
- [Redis Streams](../Sa.Outbox.Redis/Readme.md)
- [Consumer settings](Configuration/Readme.md)
- [HTTP and tracing](Configuration/Tracing.md)
- [Understand delivery and result codes](Delivery.md)
- [Read metrics and configure delivery](Monitoring.md)
- [Write a custom provider](ProviderContract.md)
- [Migrate to 0.23](Upgrading.md)

## PostgreSQL operations

[Connect via appsettings.json](../Sa.Outbox.PostgreSql/QuickConfig.md) · [Retention and delivery guards](../Sa.Outbox.PostgreSql/Retention.md) · [Cursor lag by group](../Sa.Outbox.PostgreSql/Cursors.md) · [Metric profiles and Sa.Otel](../Sa.Outbox.PostgreSql/Signals.md)

## Storage providers

Use `OutboxProviderContext` for registered routes and the effective automatic tenant detector.
An empty route list can indicate incomplete registration. Treat it as insufficient evidence for cleanup.
`IOutboxConsumerGroupCatalog` exposes settings per provider and group. Implement `IBatchLeaseRenewer`
when the storage can count renewed leases for the exact batch.

Resolve `OutboxProviderMetrics.Resolve(services, key)` when constructing the provider. It returns null
without telemetry. Register optional `OutboxMetricPolicy` and `IOutboxSampler` singletons under the same key.
Keep sampler snapshots immutable during collection. Providers using `AddSaOutboxProviderTelemetry`
must agree on shared telemetry options.

## License

MIT

## Publication time

Direct IOutboxBulkWriter callers use OutboxWriteTarget instead of OutboxPartInfo in the batch. The provider stamps every call from its trusted TimeProvider, including resubmitted batches. Replace the clock for tests. Keep business dates in the payload. Direct database writes bypass this contract.
