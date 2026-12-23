# Tune batches, locks and retries

[← Configuration](Readme.md) · [Русский](Delivery-ru.md)

## PgOutboxConsumeSettings

Per-consumer-group **minimum offsets** — a floor for the persisted offset of a consumer group (public, sealed). The public API is unchanged (UUID v7 / `DateTimeOffset`), but the cursor is now a `msg_seq` (BIGINT), so each floor is translated on first use:

- the raw floor (`Guid` v7 or `DateTimeOffset`) is stored in a `Dictionary<string, ...>` keyed by consumer group id;
- on the first load inside the advisory-lock transaction the loader resolves it to an **exclusive `msg_seq` boundary** — `MAX(msg_seq)` of the messages that still sort below the floor (0 when none do) — and caches the result per (group, tenant), so the translation cost is paid once. The resolving queries filter by `tenant_id`, so the boundary is tenant-specific; a group-only cache entry used to hand the first tenant's boundary to every other tenant.

| Member | Description |
|---|---|
| `WithMinOffset(string consumerGroupId, Guid offset)` | Sets the floor for the group (upsert — calling twice for the same group replaces the value). Expects an actual UUID v7; resolved as "skip every message whose `msg_id` sorts below this id" |
| `WithMinOffset(string consumerGroupId, DateTimeOffset offset)` | Sets the floor from a timestamp; resolved as "skip every message whose `msg_created_at` is before this instant" (second precision — the timestamp is stored as unix seconds) |

The former `GetMinOffset` reader is gone — it exposed the pre-C2 UUID cursor and has no meaning once the floor is resolved to a `msg_seq`.

### Where it is applied — `OutboxTaskLoader`

For each consumer group + tenant the loader:

1. takes an advisory lock for the group,
2. reads the persisted cursor from the `__offset$` table (`SELECT group_offset_seq WHERE consumer_group = ... AND tenant_id = ...`); if no row exists yet, inserts one initialized to the resolved floor (`0` when no floor is configured),
3. resolves (on first use per run) and caches the configured floor to its exclusive `msg_seq` boundary — per (group, tenant); see above,
4. computes the effective offset as `max(persisted offset, floor)` — the floor can only move the consumer forward, never below the configured boundary,
5. loads the batch with `... WHERE msg_seq > @offset ... ORDER BY msg_seq LIMIT n` — `msg_seq` is assigned by the database at COPY time, so a backdated or skewed application clock can never make a new message sort below the advanced cursor,
6. advances the persisted cursor to the max `msg_seq` of the loaded batch (returned by the load).

Practical effect: after an offset loss, a re-deploy, or on a group's first start, `WithMinOffset(group, DateTimeOffset.UtcNow)` makes the consumer start "from now" instead of replaying the whole historical backlog. Note the floor is evaluated against `msg_created_at` as recorded in the database — publish timestamps that are older than the floor are intentionally skipped even if they arrive late.

### Example

```csharp
settings.ConsumeSettings
    .WithMinOffset("cg_order_consumer", DateTimeOffset.UtcNow)  // skip everything published before now
    .WithMinOffset("cg_analytics", Guid.Parse("01913a2e-8f3c-7a1e-8f3c-0a2b3c4d5e6f"));
```

## PgOutboxDeliveryOptions

Per-consumer-group delivery settings bound from a single `IConfiguration` section — the section is addressed by the `configurationKey` passed to `AddBatchConsumerSingleton(..., configurationKey: ...)` / `AddBatchConsumer(..., configurationKey: ...)`. Public, sealed.

### Precedence

Each group's final `OutboxConsumerSettings` is composed in four layers, lowest → highest:

```
OutboxDefaults  →  PgPollingSettings (only with WithPolling*)  →  the group's section  →  the configure callback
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
