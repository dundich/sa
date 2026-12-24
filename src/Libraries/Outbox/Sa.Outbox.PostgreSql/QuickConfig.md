# Configure Pg Outbox from appsettings.json

[← Sa.Outbox.PostgreSql](Readme.md) · [Русский](QuickConfig-ru.md)

Here `orders` is the DI key. `Outbox` names both the section and the connection string.

```csharp
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Sa.Outbox;
using Sa.Outbox.Delivery;
using Sa.Outbox.PostgreSql;
using Sa.Outbox.PostgreSql.Configuration;
using Sa.Outbox.Publication;

var builder = Host.CreateApplicationBuilder(args);

builder.Services.AddSaOutboxUsingPostgreSql("orders",
    pg => pg.FromConfiguration("Outbox"),
    configureOutbox: outbox => outbox
        .WithTenants((_, tenants) => tenants.WithTenantIds(42, 100))
        .WithMetadata((_, types) => types.AddMetadata<OrderCreated>("orders", m => m.Id))
        .WithDeliveries(groups => groups.AddConsumer<OrderCreated>("billing")
            .WithInterval(TimeSpan.FromSeconds(1))
            .StartImmediately()
            .Run(static (message, ct) =>
            {
                Console.WriteLine(message.Id);
                return ValueTask.CompletedTask;
            })));

using var host = builder.Build();
await host.RunAsync();

public sealed record OrderCreated(string Id);
```

Minimal `appsettings.json` with indefinite retention. Supply credentials through host secrets.

```json
{
  "ConnectionStrings": {
    "Outbox": "Host=localhost;Database=orders;Username=outbox"
  },
  "Outbox": {
    "ConnectionStringName": "Outbox",
    "Postgres": {
      "Schema": "outbox",
      "Migration": { "AsBackgroundJob": true, "ExecutionInterval": "06:00:00" },
      "Cleanup": { "AsBackgroundJob": false }
    },
    "Metrics": { "Profile": "Minimal" }
  }
}
```

When omitted, `ConnectionStringName` defaults to the final section key, e.g. `Primary` for `FromConfiguration("Orders:Primary")`. Keep subscriptions and handlers in C#.

Next: [retention](Retention.md), [cursors](Cursors.md) and [Sa.Otel](Signals.md).
