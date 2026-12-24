# Pg Outbox из appsettings.json

[← Sa.Outbox.PostgreSql](Readme-ru.md) · [English](QuickConfig.md)

В примере `orders` — ключ DI, `Outbox` — имя секции и подключения.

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

Минимальный `appsettings.json` без автоматического удаления. Пароль передайте через секреты хоста.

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

Если `ConnectionStringName` пропущено, используется последнее имя секции. Для `FromConfiguration("Orders:Primary")` это `Primary`. В C# остаются подписки и обработчики.

Дальше — [сроки хранения](Retention-ru.md), [курсоры](Cursors-ru.md) и [Sa.Otel](Signals-ru.md).
