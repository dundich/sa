# Setup walkthrough

[Русский](Readme-ru.md)

[← Sa.Outbox.PostgreSql](../Readme.md)

Step-by-step wiring of the PostgreSQL provider: tenants, consumer registration, connection, serialization, poison handling, table settings and manual job runs. Part of the [`Sa.Outbox.PostgreSql`](../Readme.md) documentation; the settings reference is in [`Configuration/Readme.md`](../Configuration/Readme.md).

Use the same tenant ID for publication and delivery. A group tracks its own progress, so a second group gets its own copy.

## PostgreSQL Connection

Where inside `AddSaOutboxUsingPostgreSql`:

```csharp
.AddSaOutboxUsingPostgreSql(cfg => cfg
    .WithDataSource(ds => ds
        .Options(ob => ob.Configure(o => o.ConnectionString =
            "Host=...;Database=...;Username=...;Password=...")
        // Pooling, timeout and search path live inside the connection string itself, e.g.:
        // "Host=...;Minimum Pool Size=5;Maximum Pool Size=100;Search Path=outbox"
    ))
    // ...
)
```

## Tenant Configuration

Where inside `AddSaOutbox`:

```csharp
.AddSaOutbox(builder => builder
    .WithTenants((_, ts) => ts
        .WithTenantIds(1, 2, 3)                         // Fixed list
        // .WithAutoDetect()                             // Discover from messages at runtime
        // .WithTenantSource(myTenantSource)             // Custom ITenantSource
        // .WithTenantProvider(ct => ...)                // Func<CancellationToken, ValueTask<int[]>>
    )
    // ...
)
```

The detector behind `WithAutoDetect()` is supplied by the provider package; to replace it, register
your own at the provider level (`AddOutboxProvider(..., p => p.WithTenantDetector<MyDetector>())`).
Per-tenant parallelism is a consumer-group setting: `WithPerTenantMaxDegreeOfParallelism(4)` on the
group's `OutboxConsumerSettingsBuilder` (see below).

## Consumer Registration

Where inside `AddSaOutbox`:

```csharp
.AddSaOutbox(builder => builder
    .WithDeliveries(b => b
        // Simplest form — auto-named consumer group from type name
        .AddDeliveryScoped<GreetingConsumer, EmailSent>()

        // Custom consumer group name (allows multiple consumers for one message type)
        .AddDeliveryScoped<EmailAnalyticsConsumer, EmailSent>("analytics")

        // With inline settings
        .AddDeliveryScoped<OrderConsumer, OrderCreated>((_, settings) =>
        {
            settings
                .WithInterval(TimeSpan.FromSeconds(5))
                .StartImmediately()                     // start immediately, don't wait first interval
                .WithMaxBatchSize(16)                   // max messages per batch
                .WithMaxDeliveryAttempts(3)             // stop retrying after N attempts
                .WithLockDuration(TimeSpan.FromSeconds(10))
                .WithLookbackInterval(TimeSpan.FromDays(7));
        })
    )
    // ...
)
```

## Guides

- [Configure groups and change polling](Groups.md)
- [Serialize payloads and handle poison messages](Payloads.md)
- [Set table names and run migrations](Database.md)
- [Disable a provider or extend its settings](Registration.md)
