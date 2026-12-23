# Configuration

[Русский](Readme-ru.md)

[← Sa.Outbox](../Readme.md)

Consumer registration, consumption and publication settings, serialization, multi-tenancy and runtime management for the `Sa.Outbox` core. Part of the [`Sa.Outbox`](../Readme.md) documentation; storage and delivery are the provider's job — see [Available providers](../Providers.md#available-providers).

Start with one group. Tune the batch size for throughput, the polling interval for latency and the lease duration for slow handlers.

| Symptom | First check |
|---|---|
| No messages arrive | Compare the tenant, message type and part used by the publisher and consumer. |
| A single message waits too long | Check `BatchingWindow` before reducing the polling interval. |
| The same event is processed twice | Check handler exceptions and lease renewal. Keep side effects idempotent. |
| An HTTP request starts a new trace | Check the [consumer activity and listener](Tracing.md). |

## Choose a consumer

For a short handler use [`Run` with injected parameters](Handlers.md). For a separate consumer class choose a lifetime below.

| Registration | Input | Lifetime |
|---|---|---|
| `AddConsumer` | One payload | DI scope per message |
| `AddConsumerSingleton` | One payload | One instance per group |
| `AddBatchConsumer` | Batch of contexts | DI scope per batch |
| `AddBatchConsumerSingleton` | Batch of contexts | One instance per group |

Start with `IConsumer<T>` and `AddConsumer`. The default is one message with no batching window. Increase the fetch size to reduce storage calls.

```csharp
groups.AddConsumer<OrderConsumer, OrderCreated>("orders",
    (_, options) => options.WithMaxBatchSize(16));
```

Outbox calls the consumer sequentially up to 16 times and saves outcomes together. Successful completion acknowledges a message. An ordinary exception retries only that message while attempts remain. Forward cancellation and use `EnsureSuccessStatusCode()` when HTTP failures should trigger retries.

Size the fetch so the entire batch can finish within the lease. Make side effects idempotent even after successful calls. Use `IBatchConsumer<T>` for tenant metadata, explicit postponement, permanent errors or bulk operations. Singletons must tolerate concurrent calls and must not depend on scoped services.

## Consumer Registration

```csharp
builder.Services.AddSaOutbox(builder => builder
    .WithDeliveries(d => d
        // Singleton delivery (one instance for the whole app)
        .AddBatchConsumerSingleton<MyConsumer, MyMessage>("orders", (sp, cs) => {
            cs
                .WithMaxBatchSize(32)
                .WithLockDuration(TimeSpan.FromSeconds(10))
                .WithMaxDeliveryAttempts(5)
                .WithInterval(TimeSpan.FromSeconds(30))
                .WithInitialDelay(TimeSpan.FromSeconds(5));
        })
        // Scoped delivery (DI-scoped per delivery)
        .AddBatchConsumer<TenantAwareConsumer, EventData>("events")
    )
);
```

> **Self-bootstrapping:** `DeliveryJob` automatically registers settings into `IOutboxConsumerManager` on first execution. No separate bootstrap service needed — each job reads live snapshots from the manager, including runtime changes via `Apply()`.

A group's settings can also come from `IConfiguration` instead of code: `AddBatchConsumerSingleton` /
`AddBatchConsumer` take an optional `configurationKey`, and the core applies the
`Outbox:DeliveryGroups:{group}` section by convention — the prefix is changed (or disabled) with
`WithDeliveryConfigurationSection(...)`:

```csharp
builder.Services.AddSaOutbox(builder => builder
    .WithDeliveryConfigurationSection("Outbox:DeliveryGroups") // default; null disables the convention
    .WithDeliveries(d => d.AddBatchConsumer<OrderConsumer, OrderPlaced>("orders"))
);
```

The convention is implemented by the core, the section itself is bound by the provider package —
see [`../../Sa.Outbox.PostgreSql/Configuration/Delivery.md`](../../Sa.Outbox.PostgreSql/Configuration/Delivery.md#pgoutboxdeliveryoptions)
for the PostgreSQL binding rules (nullable properties, precedence, what is deliberately excluded).

## Consumption Settings

`OutboxConsumerSettings` is a single immutable record. All parameters are set through `OutboxConsumerSettingsBuilder`:

> **Migration note (0.22 → next):** the job-level retry-on-error setting was removed with `Sa.Schedule`'s `IfErrorRetry`. `RetryCountOnError` (on `OutboxConsumerSettings`, `OutboxDefaults` and `PgOutboxDeliveryOptions`), `WithRetryCountOnError`, `WithNoRetries` and `WithInfiniteRetries` no longer exist. The old configuration key is ignored; a delivery job's unhandled failure now closes the application on the first failure. Message-level retries (`MaxDeliveryAttempts`, courier backoff, `Retry`/`Warn`) are unaffected.

| Parameter | Default | Description |
|-----------|---------|-------------|
| `ConsumerGroupId` | — | Unique group identifier |
| `AsSingleton` | true | Singleton (one per cluster) vs Scoped |
| `Interval` | 1 min | Execution period between iterations |
| `InitialDelay` | 10 sec | Delay before first execution |
| `ConcurrencyLimit` | 1 | Number of parallel workers |
| `MaxConcurrency` | 48 | Absolute ceiling of processors |
| `IterationDelay` | 0 sec | Delay between iterations within a cycle |
| `MaxProcessingIterations` | 10 | Iterations per cycle (-1 = unlimited) |
| `LockDuration` | 10 sec | Record lock TTL |
| `LockRenewal` | 3 sec | Lock renewal interval |
| `LookbackInterval` | 7 days | History search window for unprocessed messages |
| `MaxDeliveryAttempts` | 3 | Max delivery attempts before DLQ |
| `MaxBatchSize` | 128 | Max messages per batch |
| `BatchingWindow` | 3 sec | Message aggregation window |
| `PerTenantTimeout` | 0 | Timeout per tenant processing |
| `PerTenantMaxDegreeOfParallelism` | 1 | Tenant parallelism (1 = sequential, -1 = all cores) |
| `Paused` | false | Pause flag |
| `IdleMaxInterval` | 0 (disabled) | Upper bound of the adaptive empty-queue poll back-off; must be `>= Interval` when set |

**`ConsumerGroupId` is an identity, not a label.** `AddBatchConsumerSingleton` / `AddBatchConsumer` use it verbatim
as the consumer's DI key, the settings key, the job name and part of the PostgreSQL partition name.
Only lowercase ASCII letters, digits and underscores are accepted; `es-group`, `ES_GROUP` and the
like throw `ArgumentException` instead of being silently rewritten to `es_group`, so two
registrations can never collapse into one group.

The same rule covers a name derived by `IConsumerGroupNamingStrategy` (the `AddBatchConsumerSingleton` overloads
without an id): a strategy that returns `Orders-V2` also fails registration instead of becoming
`orders_v2`. The error names the strategy as the source.

## Guides

- [Adjust polling and change a running group](Polling.md)
- [Configure publishing and serialization](Publishing.md)
- [Route tenants and register message types](Routing.md)
- [Propagate traces through HTTP and Outbox](Tracing.md)
