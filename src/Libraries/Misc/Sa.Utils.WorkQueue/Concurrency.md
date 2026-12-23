# Scale workers and pause the queue

[← Sa.Utils.WorkQueue](Readme.md) · [Русский](Concurrency-ru.md)

## Concurrency & Scaling

The queue runs up to `ConcurrencyLimit` readers concurrently (default: CPU count), never exceeding `MaxConcurrency`. The limit is mutable at runtime — readers are spawned or cancelled as needed, and queued items are not affected.

```csharp
// Configure
var opts = SaWorkQueueOptions.Create<OrderInput>(processor)
    .WithConcurrencyLimit(4)      // readers to start with
    .WithMaxConcurrency(16)       // ceiling for runtime scaling
    .WithQueueCapacity(100);      // bounded buffer size
```

```csharp
// Scale at runtime
queue.ConcurrencyLimit = 8;  // spawn more readers
queue.ConcurrencyLimit = 4;  // cancel readers (per the configured cancellation order)
queue.ConcurrencyLimit = 0;  // pause processing; set a positive value to resume
```

When a reader terminates on its own (error strategy `StopReader`, `ForceCancelReadersAsync`), `ConcurrencyLimit` decreases accordingly — set it back to the target value to restore the pool.

A limit of `0` therefore does not say *paused*: it is also what a pool that lost every reader looks like. [`PoolState`](#pool-observability) tells those apart.

## Pool Observability

`IsIdle()` answers *whether* work is pending. It does not answer *why nothing is coming for it*, and neither does anything else the queue publishes. After `ForceCancelReadersAsync` — or after every reader is lost to a `StopReader` fault — the cancelled readers give up their slots and `ConcurrencyLimit` drops to `0`, which is exactly the number a deliberate pause leaves behind. Same limit, same `IsEnabled`, opposite situations: one is a decision, the other is a fault that needs acting on.

`PoolState` names the condition in one call:

| State | Meaning | Response |
|-------|---------|----------|
| `Active` | Running, at least one reader live | — |
| `Paused` | `ConcurrencyLimit` was set to `0` on purpose | Raise the limit when work should resume |
| `NoReaders` | Enabled, not paused, no readers left | Re-arm: set `ConcurrencyLimit` above `0`. This is the one that means something is wrong |
| `Stopped` | Shut down or disposed | — |

```csharp
switch (queue.PoolState)
{
    case SaWorkPoolState.NoReaders:
        logger.LogError("work queue {Queue} lost every reader; re-arming", name);
        queue.ConcurrencyLimit = 4;          // the documented response
        break;

    case SaWorkPoolState.Paused:
        logger.LogInformation("work queue {Queue} is paused with {Pending} item(s) pending",
            name, queue.QueueTasks);
        break;
}
```

A stopped queue reports `Stopped` rather than `Paused` even if its limit was `0` when it stopped — there is no pool left to describe, and the shutdown is the reason nothing is happening, not the pause.

It is a snapshot, not a value that stays true: pausing a running queue or re-arming an empty one changes it on the next read. It is meant for a log line, a metric or a health check — all of which read it once and act.

`WaitForIdleAsync` does not work this out for itself: when it decides a pending queue will never drain, it reads `PoolState` and acts on that one value. So the state a caller polls, the warning it logs and the exception it throws are the same answer by construction rather than by three checks that have to be kept in agreement — and a stopped queue is waited on properly, since `Stopped` is neither of the two dead ends.

## Reader Cancellation Order

Determines which readers to cancel when `ConcurrencyLimit` is decreased at runtime (default: `Lifo`).

```csharp
var opts = SaWorkQueueOptions.Create<OrderInput>(processor)
    .WithReaderCancellationOrder(SaReaderCancellationOrder.RoundRobin);
```

| Strategy | Behaviour | Best for |
|----------|-----------|----------|
| `Lifo` (default) | Cancels the most recently created readers | CPU-bound tasks, cache locality |
| `Fifo` | Cancels the oldest readers | Resource rotation, even lifetime distribution |
| `RoundRobin` | Cyclic reader cancellation | Stable workers, balanced load |
| `Random` | Random reader cancellation | Testing, avoiding patterns |

## Reader Cancel Modes

Controls how in-flight work is treated when readers are removed at runtime (limit decrease, or pause via `ConcurrencyLimit = 0`).

```csharp
var opts = SaWorkQueueOptions.Create<OrderInput>(processor)
    .WithReaderCancelMode(SaReaderCancelMode.Soft);
```

| Mode | Behaviour | Best for |
|------|-----------|----------|
| `Hard` (default) | The in-flight item is cancelled immediately (`Cancelled`) and dropped | Fast stop, work that is cheap to interrupt |
| `Soft` | The removed reader finishes its current item (`Completed`) before exiting; items still in the channel stay queued | Expensive-to-interrupt work (I/O, third-party calls, long computations) |

`ForceCancelReadersAsync` and `ShutdownAsync` **always** interrupt in-flight work regardless of the mode.
