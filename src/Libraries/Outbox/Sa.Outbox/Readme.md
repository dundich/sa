# Sa.Outbox

[Русский](Readme-ru.md)

Publish a message now and let a consumer process it later. Start in memory to see the full round trip without a database. The queue is lost when the process exits.

## First run

From the repository root with the .NET 10 SDK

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

## Guides

[Browse the guides on GitHub](https://github.com/dundich/Sa/tree/main/src/Libraries/Outbox/Sa.Outbox)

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

## License

MIT
