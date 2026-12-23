# Control polling and consumer groups

[← Delivery](Readme.md) · [Русский](Polling-ru.md)

## Empty-queue back-off

The delivery job is timer-driven by `Sa.Schedule`. On every tick it drains the backlog greedily; when nothing is found the wait until the following tick is otherwise a fixed `Interval`. `IEmptyQueueWaitStrategy` lets a consumer group back off while its queue stays empty, instead of polling the database at the base rate forever.

- **`FixedIntervalWaitStrategy`** — the explicit opt-out: always returns `Interval`, the pre-existing behavior. Register it explicitly with `WithIdleWaitStrategy<FixedIntervalWaitStrategy>()`; the DI default is the exponential strategy below.
- **`ExponentialIdleWaitStrategy`** (the DI default) grows the wait per consecutive empty poll: after `n` empty polls it returns `min(IdleMaxInterval, Interval * multiplier^(n-1))`, jittered downwards and clamped to `[Interval, IdleMaxInterval]`.

Adaptive back-off is **off by default**: `IdleMaxInterval` defaults to `TimeSpan.Zero`, and both strategies return `Interval` unchanged in that case. Enable it per group with `WithIdleBackoff(maxInterval)` (or disable explicitly with `WithFixedInterval()`); `maxInterval` must be `>= Interval`. Swap the algorithm globally through DI or `IOutboxBuilder.WithIdleWaitStrategy<T>()` (or `WithIdleWaitStrategy(instance)`).

Group state lives in one `OutboxIdleState` per consumer group (`IOutboxIdleStateRegistry`). `DeliveryJob` reports the handled count after each run: any work resets the state to `Interval`, an empty run advances it by one step, and a run while `Paused` resets it so resuming starts from `Interval`. `AdaptiveIdleTiming` (an `IJobTiming`) reads `CurrentInterval` before every iteration. The settings snapshot stays fixed for the cycle, so a runtime `Apply` is honored on the next iteration.

### Configuring the wait policy

A wait policy has two independent parts: the **per-group cap** (`IdleMaxInterval`) that opts a consumer group into back-off, and the **global algorithm** (`IEmptyQueueWaitStrategy`) that computes each step.

**1. Per-group opt-in with the built-in exponential policy.** Short base interval while work is flowing, growth up to a cap while the queue stays empty:

```csharp
services.AddSaOutbox(builder => builder
    .WithDeliveries(d => d
        .AddBatchConsumerSingleton<OrderConsumer, OrderPlaced>("orders", (_, cs) => cs
            .WithInterval(TimeSpan.FromSeconds(5))      // poll every 5 s while work is flowing
            .WithIdleBackoff(TimeSpan.FromMinutes(2))   // grow (x2) up to 2 min while empty
        )
    ));
```

Waiting sequence: `5 s → 10 s → 20 s → 40 s → 80 s → 120 s → 120 s …` (each step jittered downwards by up to 20%). The first delivered message resets it to `5 s`.

**2. Keep one group fixed.** Back-off is opt-in, so a group that must stay responsive simply omits `WithIdleBackoff`; `WithFixedInterval()` states that intent explicitly:

```csharp
.AddBatchConsumerSingleton<OrderConsumer, OrderPlaced>("orders", (_, cs) => cs
    .WithInterval(TimeSpan.FromSeconds(1))
    .WithFixedInterval());     // always 1 s — equivalent to not opting in
```

**3. Tune the built-in algorithm globally.** Pass an instance to change its parameters (slower growth, more jitter):

```csharp
services.AddSaOutbox(builder => builder
    .WithIdleWaitStrategy(new ExponentialIdleWaitStrategy(multiplier: 1.5, jitter: 0.3))
    .WithDeliveries(/* … groups that call WithIdleBackoff … */));
```

**4. Plug in a custom algorithm.** Implement `IEmptyQueueWaitStrategy` and register it by type; every opted-in group uses it:

```csharp
public sealed class LinearIdleWaitStrategy : IEmptyQueueWaitStrategy
{
    public TimeSpan GetNextWait(TimeSpan baseInterval, TimeSpan maxInterval, int consecutiveEmptyPolls)
    {
        if (maxInterval <= baseInterval) return baseInterval;            // disabled

        var grown = baseInterval * Math.Max(1, consecutiveEmptyPolls);   // linear step
        return grown >= maxInterval ? maxInterval : grown;
    }
}

services.AddSaOutbox(builder => builder
    .WithIdleWaitStrategy<LinearIdleWaitStrategy>()
    .WithDeliveries(/* … */));
```

> Use `WithIdleWaitStrategy<T>()` to let the DI container create the algorithm; use `WithIdleWaitStrategy(instance)` only to pass constructor arguments to a built-in type. With neither call the DI default is `ExponentialIdleWaitStrategy.Shared` — which is inert until a group opts in.

## Consumer settings

`OutboxConsumerSettings` is an immutable `record`; `OutboxConsumerManager` stores and replaces whole snapshots, so a setting can never change under an in-flight delivery.

| Setting | Default | Builder | Notes |
|---|---|---|---|
| `ConsumerGroupId` | — | `WithConsumerGroupId` | Required; also the DI key for the consumer |
| `AsSingleton` | `true` | `AddBatchConsumerSingleton` / `AddBatchConsumer` | One instance per key in the DI container or a fresh scope per batch |
| `Interval` | 1 min | `WithInterval` | Job periodicity |
| `InitialDelay` | 10 s | `WithInitialDelay` / `StartImmediately` | Delay before the first run after startup |
| `ConcurrencyLimit` | 1 | `WithConcurrencyLimit` | Group-level schedule concurrency |
| `MaxConcurrency` | 48 | `WithMaxConcurrency` | Upper bound of the group's scheduled concurrency |
| `MaxBatchSize` | 128 | `WithMaxBatchSize` | Upper bound for `IDeliveryBatcher` |
| `MaxProcessingIterations` | 10 | `WithMaxProcessingIterations` / `WithSingleIteration` / `WithUnlimitedIterations` | `-1` = greedy until the queue drains |
| `IterationDelay` | zero | `WithIterationDelay` | With zero and `-1` the loop becomes a hot drain loop |
| `LockDuration` | 10 s | `WithLockDuration` / `WithNoLockDuration` | Must be `> 0` |
| `LockRenewal` | 3 s | `WithLockRenewal` | Must satisfy `0 < LockRenewal < LockDuration` |
| `LookbackInterval` | 7 days | `WithLookbackInterval` | Lower bound of the selection window |
| `MaxDeliveryAttempts` | 3 | `WithMaxDeliveryAttempts` | Exhausting it turns `Warn` into 508 |
| `BatchingWindow` | 3 s | `WithBatchingWindow` / `WithNoBatchingWindow` | `ToDate = now - BatchingWindow` — trades latency for batching |
| `PerTenantTimeout` | zero | `WithPerTenantTimeout` | Zero = no timeout |
| `PerTenantMaxDegreeOfParallelism` | 1 | `WithPerTenantMaxDegreeOfParallelism` / `WithTenantSequentialProcessing` / `WithTenantMaxParallelism` | `1` = sequential, `-1` = one per CPU; `0` is rejected |
| `Paused` | `false` | `Paused` / `Resumed` | Checked on every loop iteration |
| `IdleMaxInterval` | zero (disabled) | `WithIdleBackoff(max)` / `WithFixedInterval` | Upper bound of the empty-queue poll back-off; must be `>= Interval` when set |

On first resolution of `IOutboxConsumerManager`, the manager applies defaults, provider settings and the group section in that order. It then invokes `configure` once per group with the root `IServiceProvider`. Read the result through `GetSettings` after building the container.

Registration fixes `ConsumerGroupId`, `ProviderKey` and `AsSingleton`. Changing them via `Apply` throws `InvalidOperationException`. Mixing `AddBatchConsumerSingleton` and `AddBatchConsumer` for one provider and group fails when resolving the manager. `Unregister` removes the settings but leaves the DI lifetime intact. The default provider also supports the legacy string group key. For disposable consumers that key returns a forwarding wrapper. Only the composite registration owns the underlying instance.

### Lock invariants

```csharp
LockDuration  > TimeSpan.Zero
LockRenewal   > TimeSpan.Zero  &&  LockRenewal < LockDuration
```

Both are enforced in `OutboxConsumerSettings.Validate()`, which runs on `TryRegister` and on every `Apply`. A zero `LockDuration` would leave a task in `Processing` forever after a worker crash; a zero `LockRenewal` throws inside `PeriodicTimer`. `WithNoLockDuration()` sets a 50 ms TTL (`OutboxConsumerSettingsBuilder.NoLockDuration`) — effectively no lock, at the cost of possible re-delivery.

## Runtime control

`IOutboxConsumerManager` is the registry the delivery job reads from, and the handle for operational control:

| Member | Behaviour |
|---|---|
| `TryRegister` | Validates the settings, adds them if the group is unknown, returns `false` if already present. Notifies subscribers **outside** the lock |
| `Apply` | Runs the transform **outside** the lock (so a transform may call back into the manager), validates the result, then swaps it in if the snapshot it transformed is still current; retries the transform otherwise. Throws if the group is not registered |
| `Get` / `IsRegistered` / `IsPaused` | Lock-protected reads |
| `Pause` / `Resume` | `Apply(group, s => s with { Paused = ... })` — takes effect on the next loop iteration |
| `Unregister` | Drops settings and listeners |
| `GetAllConsumerGroupIds` | Returns a **copy**, not a live view — the lock is released before the caller enumerates, so handing out the live key collection would expose concurrent mutations and throw |
| `Subscribe` | Returns an `IDisposable` handle. Listeners are invoked over a snapshot taken under the lock; a throwing subscriber is logged through `ILogger` and does not stop the others |

Because settings are replaced atomically, a runtime `Apply` is observed by the next iteration and never mid-batch.
