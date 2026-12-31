# Configure groups and change polling

[← Setup walkthrough](Readme.md) · [Русский](Groups-ru.md)

Register each group ID only once within a PostgreSQL provider. Each tenant has one cursor
per group. Several groups can receive the same message type. Assign different `part` values
to distinct CLR types with the same short name because delivery filters omit the namespace.
Startup rejects conflicting routes. Independent providers can reuse a group ID.

Before writing, the provider checks the CLR type against the local consumer registered
for the same `part` and short name. A mismatch throws `ArgumentException` on ordinary
publishes and returns `Rejected` from `PublishBatchDetailedAsync`. This also applies
inside caller-owned transactions. If the consumer only runs in another process,
coordinate the types and `part` values across applications.

For registered groups, `RentDelivery<TMessage>` checks the part, short name and CLR
type before loading tasks. A mismatch throws `ArgumentException` and leaves the cursor
unchanged. This also applies to `ProcessMessages<TMessage>`. For groups without a
local registration, the low-level API uses the supplied filter.

## Per-group Settings from Configuration (`configurationKey`)

The explicit-`consumerGroupId` overloads of `AddBatchConsumerSingleton` / `AddBatchConsumer` take an optional `configurationKey` — the path of an `IConfiguration` section holding that group's settings (bound to `PgOutboxDeliveryOptions`; see [Configuration/Readme.md](../Configuration/Delivery.md#pgoutboxdeliveryoptions)):

```csharp
.AddBatchConsumer<OrderConsumer, OrderCreated>(
    "cg_order_consumer",
    (_, settings) => settings
        .StartImmediately()
        .WithMaxBatchSize(16),
    configurationKey: "DeliveryGroups:cg_order_consumer")
```

Group settings in order of increasing priority

```
OutboxDefaults  →  PostgreSQL  →  configuration section  →  configure callback
```

- **Which section** — by convention `Outbox:DeliveryGroups:{groupId}`; an explicit `configurationKey` wins over it, and `configurationKey: ""` opts the group out. The convention prefix is changed by `IOutboxBuilder.WithDeliveryConfigurationSection(...)`; `null` disables it.
- **Key given** — the section's non-null values land between the defaults and the `configure` callback; a partially-filled section overrides only what it names.
- **No key** — the group reads the conventional section when it exists; sections under other prefixes are not read.
- An absent or empty section is a no-op.
- `Paused` is runtime state (`IOutboxConsumerManager`), `AsSingleton` is fixed by which method you call, and the group identity is pinned to the explicit `consumerGroupId` argument — none of them comes from the section.

The section just has to be part of the `IConfiguration` registered in DI (e.g. appsettings.json under `Host.CreateDefaultBuilder`); the provider reads it lazily at startup, so editing the section and restarting is the configuration workflow.

## Consumer group settings (`OutboxConsumerSettingsBuilder`)

`OutboxConsumerSettingsBuilder` — the single fluent builder for all consumer group settings:

| Method | Default | Description |
|---|---|---|
| `WithInterval(span)` | 1 min | Polling interval |
| `WithInitialDelay(span)` | 10 s | Delay before the first run after startup |
| `StartImmediately()` | — | Start without waiting for the first interval |
| `WithConcurrencyLimit(n)` | 1 | Concurrent jobs in the group |
| `WithMaxConcurrency(n)` | 48 | Max simultaneously running jobs within the group (high — for cloud deployments with connection pooling; override for local/small deployments) |
| `WithMaxBatchSize(n)` | 1024 | Max messages per batch |
| `WithMaxProcessingIterations(n)` | 10 | Iterations per cycle (`-1` = drain until empty) |
| `WithSingleIteration()` | — | One iteration (testing) |
| `WithUnlimitedIterations()` | — | Drain until empty |
| `WithIterationDelay(span)` | 0 s | Delay between iterations within a cycle |
| `WithIdleBackoff(span)` | — | Enable adaptive empty-queue back-off up to `maxInterval` (must be `>= Interval`) |
| `WithFixedInterval()` | — | Explicitly keep a fixed poll interval (no back-off) |
| `WithLockDuration(span)` | 30 s | Lock TTL for a rented message |
| `WithLockRenewal(span)` | 10 s | Lock renewal interval |
| `WithLookbackInterval(span)` | 7 days | How far back to scan for unprocessed messages |
| `WithMaxDeliveryAttempts(n)` | 3 | Stop retrying a message after N attempts |
| `WithBatchingWindow(span)` | 3 s | Window for accumulating messages into a batch |
| `WithNoBatchingWindow()` | — | Take everything available now |
| `WithPerTenantTimeout(span)` | 0 (none) | Per-tenant processing timeout |
| `WithPerTenantMaxDegreeOfParallelism(n)` | 1 (sequential) | Per-tenant parallelism (`-1` = one per CPU) |
| `WithTenantSequentialProcessing()` | 1 | Sequential processing per tenant |
| `WithTenantMaxParallelism()` | -1 | Max parallelism per tenant |
| `Paused(bool)` | false | Pause the consumer group |
| `Resumed()` | — | Unpause |
| `AsSingleton(bool)` | true | Singleton (one per cluster) vs scoped consumer |
| `WithTag(object)` | — | Free-form tag for the group (diagnostics) |

PostgreSQL manual readers and background consumers use a 30-second lease and renew it every 10 seconds by default.
Groups with an explicit TTL of 10 seconds or less and no explicit renewal interval retain the previous 3-second interval.
For TTLs of 3 seconds or less, specify a shorter interval explicitly. Renewal must always be shorter than the TTL.

## Latency budget for every group at once

Instead of repeating `Interval` / `IdleMaxInterval` / `InitialDelay` on each `AddBatchConsumerSingleton`, set them once on the provider. These are defaults — a group's configuration section and its callback still win:

```csharp
services.AddSaOutboxUsingPostgreSql(cfg => cfg
    .WithDataSource(...)
    .WithPollingBudget(TimeSpan.FromMinutes(1)));   // idle group: ~48 s worst case
// or one of: .WithPollingProfile(PgPollingProfile.Quiet / Balanced / Responsive)
```

`WithPollingBudget` splits the budget as `BatchingWindow (3 s) + reserve (max(5 s, 20%)) + IdleMaxInterval` and sets `MaxProcessingIterations = -1` so a burst is drained in the same cycle. See [`Configuration/Readme.md` → `PgPollingSettings`](../Configuration/Polling.md#pgpollingsettings) for the value tables. Nothing is registered unless one of these methods is called.

## Runtime settings management

Settings are automatically registered in `IOutboxConsumerManager` on first job startup. For runtime changes:

```csharp
var manager = host.Services.GetRequiredService<IOutboxConsumerManager>();

// Atomic swap — the new snapshot is applied on the next iteration
manager.Apply("cg_order_consumer", s => s with { MaxBatchSize = 64 });

// Pause / Resume
manager.Pause("cg_order_consumer");
manager.Unpause("cg_order_consumer");

// Subscribe to changes
using var sub = manager.Subscribe("cg_order_consumer", updated =>
{
    // react to settings changes
});

// Check state
bool paused = manager.IsPaused("cg_order_consumer");
```
