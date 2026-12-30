# Tune batches, locks and retries

[← Configuration](Readme.md) · [Русский](Delivery-ru.md)

PostgreSQL defaults to **1024 messages** per manual read or scheduled batch. Single-message consumers default to one. Publication settings are independent.

ACK uses one finish statement per non-empty batch, including batches of 4096 or 8192 messages. Parameter arrays grow with the batch size and contain delivery metadata only. Error records and partition setup use separate commands.

Set `MaxBatchSize` in the group section or use `WithMaxBatchSize(n)` in code. The optional `batchSize` in `ReadAsync` overrides the limit for one call. Reduce the limit when processing large payloads, slow handlers or many tenants concurrently.

## PgOutboxConsumeSettings

`WithMinOffset` sets the earliest timestamp for a group. On first load Outbox computes the boundary using only that tenant and message part. A higher sequence in another part may commit first and must not move this cursor.

The boundary is `MIN(msg_seq) - 1` among qualifying messages. When none qualify, it is the highest sequence for the same tenant and part, or 0 if empty. The loader caches this value by group, tenant and part and also checks the timestamp on each load.

| Member | Description |
|---|---|
| `WithMinOffset(string consumerGroupId, DateTimeOffset offset)` | Skip messages with a `msg_created_at` before this instant, at one-second precision |

The last configured date wins. When upgrading from the UUID overload, choose a publication time explicitly. UUID order can differ from publication order.

### How the cursor advances

1. `OutboxTaskLoader` takes a transaction advisory lock for the group and tenant and reads the cursor from `__offset$`.
2. If the cursor is missing, the loader initializes it to the computed boundary or zero when no floor is configured.
3. The loader selects messages with `msg_seq` above the greater of the cursor and the boundary, checks the date and orders by `msg_seq`.
4. After loading a batch, the cursor advances to its highest `msg_seq`.

`WithMinOffset(group, DateTimeOffset.UtcNow)` lets a new group skip the backlog. Earlier publish timestamps are excluded even on late arrivals. Changing the floor does not rewind a persisted cursor.

### Example

```csharp
settings.ConsumeSettings
    .WithMinOffset("cg_order_consumer", DateTimeOffset.UtcNow)  // skip everything published before now
    .WithMinOffset("cg_analytics", new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
```

## PgOutboxDeliveryOptions

Per-consumer-group delivery settings bound from a single `IConfiguration` section — the section is addressed by the `configurationKey` passed to `AddBatchConsumerSingleton(..., configurationKey: ...)` / `AddBatchConsumer(..., configurationKey: ...)`. Public, sealed.

### Precedence

Each group's final `OutboxConsumerSettings` is composed in four layers, lowest → highest:

```
OutboxDefaults  →  PostgreSQL MaxBatchSize  →  PgPollingSettings (only with WithPolling*)  →  the group's section  →  the configure callback
```

**Which section.** By convention a group reads `Outbox:DeliveryGroups:{groupId}` (the prefix is changed by `IOutboxBuilder.WithDeliveryConfigurationSection`; `null` disables the convention). An explicit `configurationKey` on `AddBatchConsumerSingleton` wins over the convention, and an explicit empty string (`configurationKey: ""`) opts that group out. A missing section is a no-op.

- **`PgPollingSettings`** is applied first, and only for the properties it sets (`Interval`, `IdleMaxInterval`, `InitialDelay`, `MaxProcessingIterations` and — only when set explicitly — `BatchingWindow` / `PerTenantMaxDegreeOfParallelism`). Without `WithPolling*` the layer does not exist at all.
- A **partially-filled** section overrides only the properties it names; every other property keeps whatever the builder already carries (`OutboxDefaults`, a `PgPollingSettings` value, or an earlier override).
- A group **without** a `configurationKey` reads the conventional section `Outbox:DeliveryGroups:{groupId}` (when it exists) and is shaped by `OutboxDefaults` + `PgPollingSettings` + `configure`; sections under other prefixes are not read.
- An **absent** or **present-but-empty** section is a no-op (every property binds to null → nothing is applied).

### Bindable properties

All 15 `OutboxConsumerSettings` scalars are bindable and **nullable** — `null` means "not specified, keep current":

| Property | Type | Notes |
|---|---|---|
| `Interval` | `TimeSpan?` | Job execution period |
| `InitialDelay` | `TimeSpan?` | Delay before the first run after startup |
| `ConcurrencyLimit` | `int?` | Group-level schedule concurrency limit |
| `MaxConcurrency` | `int?` | Max simultaneously running jobs within the group |
| `MaxBatchSize` | `int?` | Upper bound for the rented batch size |
| `MaxProcessingIterations` | `int?` | Iterations per cycle (`-1` = drain until empty) |
| `IterationDelay` | `TimeSpan?` | Delay between processing iterations within a cycle |
| `LockDuration` | `TimeSpan?` | Lock TTL for a rented task |
| `LockRenewal` | `TimeSpan?` | Lock renewal interval |
| `LookbackInterval` | `TimeSpan?` | How far back to scan for unprocessed messages |
| `MaxDeliveryAttempts` | `int?` | Delivery-attempt budget before dead-lettering |
| `BatchingWindow` | `TimeSpan?` | Window for accumulating messages into a batch |
| `PerTenantTimeout` | `TimeSpan?` | Per-tenant processing timeout (`0` = none) |
| `PerTenantMaxDegreeOfParallelism` | `int?` | Per-tenant parallelism (`1` = sequential, `-1` = one per CPU) |
| `IdleMaxInterval` | `TimeSpan?` | Upper bound for the adaptive empty-queue back-off (`0` = disabled) |

`TimeSpan` values bind from the standard `HH:mm:ss` form (`00:00:30`); `int` from a plain integer.

### Deliberately excluded

Two `OutboxConsumerSettings` members are **not** bindable, and on purpose:

- **`Paused`** — runtime state, controlled at runtime via `IOutboxConsumerManager.Pause` / `Resume`, not configuration.
- **`AsSingleton`** — the lifetime contract of the registration: `AddBatchConsumerSingleton` registers a keyed *singleton* consumer, `AddBatchConsumer` a keyed *scoped* consumer. It is fixed by which method you call; the group identity is likewise pinned to the explicit `consumerGroupId` argument.

### How it is applied

`PgOutboxDeliveryOptionsProvider` — the `IDeliveryGroupOptionsProvider` this package registers (replacing the base no-op) — resolves the `IConfiguration` and `PgPollingSettings` once at construction (both optional: no `IConfiguration`, or no `WithPolling*` call, simply means the corresponding layer is absent), then per delivery group:

1. `PgPollingSettings.ApplyTo(builder)` — the provider-wide polling defaults (only when `Enabled`); applied **before** the section, so the section and the callback override them.
2. `PgOutboxDeliveryOptions.FromConfiguration(configuration, configurationKey)` — returns `null` when the key is empty or the section is absent; otherwise binds the section via the source-generated `IConfigurationSection.Bind` (AOT-safe, the same choice as the partitional PostgreSql settings).
3. `PgOutboxDeliveryOptions.ApplyTo(builder)` — applies every non-null property to the settings builder, leaving nulls untouched; `IdleMaxInterval == 0` maps to `WithFixedInterval()`, a positive value to `WithIdleBackoff(...)`.

On first resolution of `IOutboxConsumerManager`, the manager applies provider and group settings, then calls `configure` once with the root `IServiceProvider`.

### Example

```jsonc
// appsettings.json
{
  "DeliveryGroups": {
    "cg_order_consumer": {
      "MaxBatchSize": 64,
      "Interval": "00:00:30",
      "IdleMaxInterval": "00:00:30",
      "MaxDeliveryAttempts": 5
    }
  }
}
```

```csharp
services.AddSaOutbox(builder => builder
    .WithDeliveries(b => b
        .AddBatchConsumerSingleton<OrderConsumer, OrderCreated>(
            "cg_order_consumer",
            (_, settings) => settings.StartImmediately(),   // the final word over the section
            configurationKey: "DeliveryGroups:cg_order_consumer")));
```

Here `MaxBatchSize` / `Interval` / `IdleMaxInterval` / `MaxDeliveryAttempts` come from the section (over `OutboxDefaults`), while `StartImmediately()` from the callback is the final word on `InitialDelay`.
