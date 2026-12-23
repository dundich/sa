# Choose a polling profile

[← Configuration](Readme.md) · [Русский](Polling-ru.md)

Start with `Balanced`. Choose `Responsive` if short delays matter more than database load. Choose `Quiet` if the queue usually sits empty. Measure the time from publish to consumer start before changing the profile again.

## PgPollingSettings

Provider-wide **polling defaults** for every consumer group that does not override them. Registered by `WithPolling` / `WithPollingProfile` / `WithPollingBudget` (see `IPgOutboxConfiguration`); without such a call the `PgPollingSettings` service is absent from the container and the provider behaves as before.

There is no reactivity here: it is plain periodic polling. The worst case for an idle group is

```
BatchingWindow + IdleMaxInterval + drain time
```

so the latency budget is split with a reserve: `BatchingWindow (3 s) + reserve + IdleMaxInterval`, where `reserve = max(5 s, 20% of the budget)`.

### Named profiles (`WithPollingProfile`)

| Profile | `Interval` | `IdleMaxInterval` | `InitialDelay` | `MaxProcessingIterations` | Worst case |
|---|---|---|---|---|---|
| `Quiet` | 30 s | 45 s | 5 s | −1 | ~48 s |
| `Balanced` (default) | 10 s | 30 s | 5 s | −1 | ~33 s |
| `Responsive` | 3 s | 15 s | 3 s | −1 | ~18 s |

### Budgeting (`WithPollingBudget`)

The budget is the upper bound of "published → processing started" for an **idle** group. It is split into three parts:

```
budget   = BatchingWindow (3 s) + reserve + IdleMaxInterval
reserve  = max(5 s, 20% of the budget)      // room for draining, many tenants and back-off jitter
Interval = max(1 s, IdleMaxInterval / 3)    // while there is work, poll three times as often
```

| Budget | `Interval` | `IdleMaxInterval` | `InitialDelay` | Worst case |
|---|---|---|---|---|
| 30 s | 7 s | 21 s | 5 s | ~24 s |
| 60 s | 15 s | 45 s | 5 s | ~48 s |
| 120 s | 31 s | 93 s | 5 s | ~96 s |

`MaxProcessingIterations` always becomes `-1`: a burst is drained in the same cycle instead of waiting for the next tick. A budget below `BatchingWindow + reserve` (i.e. ≤ 8 s with the default window) is rejected during validation. The budget does not change `BatchingWindow` itself — the window stays whatever the group or `OutboxDefaults` set.

#### Example: a one-minute budget with one exception

```csharp
services
    .AddSaOutbox(b => b.WithDeliveries(d => d
        .AddBatchConsumerSingleton<OrderConsumer, OrderCreated>("orders")            // the budget defaults
        .AddBatchConsumerSingleton<AuditConsumer, AuditEvent>("audit", (_, cs) => cs // exception: SLA matters more
            .WithInterval(TimeSpan.FromSeconds(2))
            .WithFixedInterval())))
    .AddSaOutboxUsingPostgreSql(cfg => cfg
        .WithDataSource(...)
        .WithPollingBudget(TimeSpan.FromMinutes(1)));
```

The resulting group settings — the configuration section and the callback are applied after the budget and therefore override it:

| Group | `Interval` | `IdleMaxInterval` | `InitialDelay` | `MaxProcessingIterations` | Source |
|---|---|---|---|---|---|
| `orders` | 15 s | 45 s | 5 s | −1 | `WithPollingBudget(1 min)` |
| `audit` | 2 s | 0 (fixed) | 5 s | −1 | the callback overrode `Interval` and `IdleMaxInterval` |

The same result for `audit` can be expressed in configuration, without a callback:

```jsonc
{
  "DeliveryGroups": {
    "audit": { "Interval": "00:00:02", "IdleMaxInterval": "00:00:00" }
  }
}
```

> The budget is a **default, not a hard limit**: once a group overrides `Interval` / `IdleMaxInterval`, its worst case is derived from its own values.

### Manual tuning (`WithPolling`)

```csharp
.WithPolling((_, polling) => polling
    .UseProfile(PgPollingProfile.Balanced)
    .WithPerTenantParallelism(4)                      // many tenants behind one group
    .WithBatchingWindow(TimeSpan.FromSeconds(1)))     // deliberate: affects Warn retries too
```

### Deliberately untouched

- `BatchingWindow` — `null` by default: the window is also the retry delay of an un-backoff-ed `Warn`, so it must not be changed "for free".
- `LockDuration` / `LockRenewal` / `LookbackInterval` / `MaxBatchSize` / `MaxDeliveryAttempts` — per-group decisions with their own defaults.
- `PerTenantMaxDegreeOfParallelism` — only set explicitly (`WithPerTenantParallelism`).
- `Paused` / `AsSingleton` — not polling settings (see `PgOutboxDeliveryOptions`).

Every value is validated when `PgPollingSettings` is first resolved: `Interval > 0`, `IdleMaxInterval ≥ Interval` (when enabled), `InitialDelay ≥ 0`, `MaxProcessingIterations ≥ -1`.
