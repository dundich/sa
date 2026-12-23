# Handle a full queue and failed work

[← Sa.Utils.WorkQueue](Readme.md) · [Русский](Backpressure-ru.md)

## Enqueue Strategies

`EnqueueAsync` returns `ValueTask<bool>` and behaves according to the configured `SaEnqueueStrategy` when the bounded buffer is full:

```csharp
var opts = SaWorkQueueOptions.Create<OrderInput>(processor)
    .WithEnqueueStrategy(SaEnqueueStrategy.Wait);   // Wait | Skip | Throw
```

| Strategy | Behaviour when the buffer is full | Best for |
|----------|-----------------------------------|----------|
| `Wait` (default) | Blocks until space is available, then returns `true` | Producers that should apply back-pressure |
| `Skip` | Drops the item and returns `false` (not counted in `QueueTasks`; reported as `Skipped`) | Fire-and-forget producers: metrics, telemetry, logs |
| `Throw` | Throws `SaWorkQueueFullException` (carries `QueueCapacity`, `QueuedCount`, and the item's display name) | Producers that must react explicitly to overload |

```csharp
var accepted = await queue.EnqueueAsync(input, ct);
if (!accepted)
{
    // Skip mode: the buffer was full, the item was dropped (reported as Skipped)
}

// Free slots before the buffer is full (informational)
int free = queue.AvailableCapacity;
```

A **stopped or disposed** queue always throws (`InvalidOperationException` / `ObjectDisposedException`) regardless of the strategy. Since `EnqueueAsync` is async, the exception is carried by the returned `ValueTask` — observe it with `await`.

`TryEnqueue(input)` is a non-blocking variant that never honors the strategy: it performs a single try-write — `true` when the item is accepted, `false` when the buffer is full (the item is dropped, not counted, and reported as `Skipped`). Use it on hot paths where the caller cannot block or `await`. A stopped or disposed queue still throws — synchronously this time.

`EnqueueManyAsync(inputs, ct)` adds several items in a single call and returns the number accepted (`ValueTask<int>`). Each item honors the configured strategy: `Wait` blocks until space is available, so all items are eventually accepted; `Skip` drops the items that no longer fit, reporting each of them as `Skipped`; `Throw` throws `SaWorkQueueFullException` as soon as the buffer becomes full, carrying `AcceptedCount` and `TotalCount`. Items accepted before a `Throw` failure remain in the queue.

### Producer cancellation

In 0.22, `Detached` is the default. The token in `EnqueueAsync(item, ct)` cancels admission. Accepted work survives the end of an HTTP request. To restore the previous behavior, set `.WithProducerCancellation(SaProducerCancellationMode.Observe)`. A cancellable execution token requires a linked `CancellationTokenSource` while the processor runs.

Pass both tokens explicitly to override the queue setting for one item.

```csharp
await queue.EnqueueAsync(item, admissionToken: requestToken, executionToken: stoppingToken);
```

### Pending writers and batches

`QueueCapacity` bounds buffered work. `MaxPendingWriters` limits concurrent writes waiting for space under `Wait`. It defaults to 1024. Zero forbids waiting. When both limits are reached, the write throws `SaWorkQueueFullException`. For batches, `AcceptedCount` tells you how many items were accepted. Cancellation releases the waiting slot. Account for the payloads and arrays retained by each pending call.

`TryEnqueueMany(ReadOnlySpan<TInput>)` returns the accepted prefix length. Retry the untouched remainder if needed. No callbacks are raised for that remainder. `EnqueueManyAsync(ReadOnlyMemory<TInput>, ct)` follows the queue strategy. Keep the memory unchanged until completion. Lazy sources can still use the `IEnumerable<TInput>` overload.

### Migrating to 0.22

Replace synchronous stop calls with `await queue.ShutdownAsync()` and `await queue.ForceCancelReadersAsync(timeout, ct)`. An emergency stop without a timeout waits indefinitely for readers. Synchronous `Dispose()` remains available for DI.

Status callbacks now take `(input, result)`. The `SaWorkResult` struct carries `Status`, `CancelReason` and `Error`. Buffer drains set the reason and leave `Error` null. Exceptions from the processor remain available through `Error`.

## Error Strategies

Controls what happens when `ISaWork<TInput>.ExecuteAsync` throws.

```csharp
var opts = SaWorkQueueOptions.Create<OrderInput>(processor)
    .WithHandleItemFaulted((input, ex) =>
        ex is OutOfMemoryException
            ? SaExecutionErrorStrategy.ShutdownQueue
            : SaExecutionErrorStrategy.Continue);
```

| Strategy | Behaviour |
|----------|----------|
| `Continue` | Mark item as `Faulted`, continue processing remaining items |
| `StopReader` | Mark item as `Faulted`, stop current reader (capacity decreases; restore via `ConcurrencyLimit = X`) |
| `ShutdownQueue` (default) | Mark item as `Faulted`, trigger full queue shutdown |

For fault-tolerant pipelines, override the default to `Continue` or `StopReader`.

## Status Lifecycle

Each item flows through statuses communicated via the `StatusChanged` callback:

```csharp
var opts = SaWorkQueueOptions.Create<OrderInput>(processor)
    .WithStatusCallback((input, result) =>
    {
        // e.g. logger.LogDebug("Order {Id} → {Status}", input.OrderId, result.Status);
    });
```

| Status | Meaning |
|--------|---------|
| `Running` | Item is being processed |
| `Completed` | Finished successfully |
| `Faulted` | Unhandled error occurred |
| `Cancelled` | Cancelled by system (shutdown, timeout) |
| `Aborted` | Cancelled explicitly by caller's token |
| `Skipped` | Not accepted because the buffer was full (`Skip` strategy, `TryEnqueue`, or `EnqueueManyAsync`); the item was never processed |
