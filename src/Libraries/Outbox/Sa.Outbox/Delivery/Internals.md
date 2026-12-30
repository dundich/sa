# Pipeline files and DI registration

[← Delivery](Readme.md) · [Русский](Internals-ru.md)

## File structure

| File | Responsibility |
|---|---|
| `IDeliveryBuilder.cs` / `DeliveryBuilder.cs` | Fluent registration of consumer groups (`AddBatchConsumerSingleton` / `AddBatchConsumer`) |
| `Job/Setup.cs` | `AddDeliveryJob` — builds settings, registers the keyed consumer, wires the Sa.Schedule job |
| `Job/DeliveryJob.cs` | `DeliveryJob<TMessage>` — the `IJob` entry point; resolves settings by job name, calls `ProcessMessages` and reports the run outcome to the idle state |
| `Job/DeliveryJobInterceptor.cs` | Sa.Schedule interceptor hooked into every delivery job |
| `IDeliveryProcessor.cs` / `DeliveryProcessor.cs` | The greedy loop over tenants; owns iteration and batch bookkeeping |
| `IDeliveryTenant.cs` / `DeliveryTenant.cs` | Invoke the scheduled handler for one tenant |
| `DeliveryBatchReader.cs` | Shared filtering, batch sizing and acquisition |
| `DeliveryBatch.cs` / `DeliveryBatch.Lease.cs` | Lease renewal, confirmation and buffer cleanup for both modes |
| `IDeliveryCourier.cs` / `DeliveryCourier.cs` | Invokes the consumer, converts exceptions to `Warn` (a cancellation of the cycle is rethrown), applies the post-handle policy |
| `IDeliveryLifetimeInvoker.cs` / `DeliveryLifetimeInvoker.cs` | Resolves `IBatchConsumer<TMessage>` — one cached singleton instance, or a fresh DI scope per batch |
| `IDeliveryBatcher.cs` / `DeliveryBatcher.cs` | Default batch-size calculator (passthrough stub returning `MaxBatchSize`) |
| `DeliveryStatusCode.cs` | The status scale plus the `IsPending` / `IsSuccess` / `IsWarning` / `IsError` classifiers |
| `DeliveryStatus.cs` | `readonly record struct` describing one delivery attempt outcome |
| `OutboxContext.cs` | `IOutboxContextOperations<TMessage>` — the API a consumer uses to accept, retry or reject a message |
| `IOutboxContextFactory.cs` / `OutboxContextFactory.cs` | Creates contexts for rented rows |
| `OutboxConsumerSettings.cs` | Immutable settings snapshot (`record`) — the single source of truth for a consumer group |
| `OutboxConsumerSettingsBuilder.cs` | Fluent builder used both at bootstrap and for partial runtime updates |
| `OutboxDefaults.cs` | Default value for every setting, in one place |
| `IOutboxConsumerManager.cs` / `OutboxConsumerManager.cs` | Thread-safe runtime registry: register / apply / pause / resume / subscribe |
| `IDeliverySnapshot.cs` / `DeliverySnapshot.cs` | Lazily materialised view of jobs, message parts and consumer settings (used by the outbox load step) |
| `IDeliveryBackoffStrategy.cs` / `ExponentialDeliveryBackoffStrategy.cs` | Default backoff with jitter: `min(maxDelay, baseDelay * 2^(attempt-1)) * jitter` |
| `IEmptyQueueWaitStrategy.cs` / `FixedIntervalWaitStrategy.cs` / `ExponentialIdleWaitStrategy.cs` | Wait between polls of an empty queue: fixed or exponential with jitter (the DI default) |
| `OutboxIdleState.cs` | Per-group consecutive-empty counter feeding the adaptive schedule |
| `AdaptiveIdleTiming.cs` | `IJobTiming` reading `OutboxIdleState.CurrentInterval` for the next occurrence |
| `OutboxIdleStateRegistry.cs` | Registry of `OutboxIdleState` per consumer group (interface + default impl) |
| `FilterFactory.cs` | Builds an `OutboxMessageFilter` from settings |
| `OutboxDeliveryMessage.cs` | A rented row: message payload plus delivery info |
| `OutboxTaskDeliveryInfo.cs` | Task-level delivery info (`TaskId`, `DeliveryId`, `Attempt`, `LastErrorId`, `Status`) |
| `IConsumerGroupNamingStrategy.cs` | Consumer-group naming strategy (default: `cg_{hash}` of the consumer type); a custom name must be `[a-z0-9_]` because it is used verbatim |
| `Setup.cs` | `AddOutboxDelivery` — DI wiring for everything above |

## DI registration

`Setup.AddOutboxDelivery` registers, all via `TryAdd*` so any of them can be overridden before the call:

```
FilterFactory (singleton)
IOutboxContextFactory      → OutboxContextFactory
IDeliveryBatcher           → DeliveryBatcher
IDeliveryProcessor         → DeliveryProcessor
IDeliveryCourier           → DeliveryCourier
IDeliveryTenant            → DeliveryTenant
IDeliveryLifetimeInvoker   → DeliveryLifetimeInvoker
IDeliverySnapshot          → DeliverySnapshot
IOutboxConsumerManager     → OutboxConsumerManager
IEmptyQueueWaitStrategy    → ExponentialIdleWaitStrategy
IOutboxIdleStateRegistry   → OutboxIdleStateRegistry
```

It also calls `AddOutboxPartitional()` (tenant support) and `AddMessagesMetadata()`, then invokes your `IDeliveryBuilder` callback.
