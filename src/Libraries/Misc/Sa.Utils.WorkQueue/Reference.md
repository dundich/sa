# Queue API, memory and shutdown

[← Sa.Utils.WorkQueue](Readme.md) · [Русский](Reference-ru.md)

## API — `ISaWorkChannel<TInput>`

| Member | Kind | Description |
|--------|------|-------------|
| `EnqueueAsync(input, ct)` | Method | Add a task; returns `false` only in `Skip` mode when the buffer is full |
| `TryEnqueue(input)` | Method | Non-blocking enqueue; returns `false` when the buffer is full (strategy-independent) |
| `EnqueueManyAsync(inputs, ct)` | Method | Batch enqueue; returns the number of items accepted (each item honors the configured strategy) |
| `WaitForIdleAsync(failIfNoProgress, ct)` | Method | Wait until all tasks complete. Returns immediately when a *running* queue is explicitly paused (`ConcurrencyLimit = 0`) or has no readers — in both states pending work can never drain. A **stopped** queue is waited on normally even if its limit was `0`: the shutdown drains the buffer, and that drain is the thing being waited for. `failIfNoProgress: true` turns a no-progress state into `InvalidOperationException` instead of a silent return, carrying the message that matches the cause |
| `ShutdownAsync()` | Method | Cancellation shutdown: cancels all readers (in-flight work is interrupted, not finished), waits for readers bounded by `ShutdownTimeout`, drains the rest of the buffer as `Faulted` |
| `ForceCancelReadersAsync(timeout, ct)` | Method | Async emergency stop with optional timeout |
| `IsIdle()` | Method | `true` if no pending/active tasks |
| `PoolState` | Property | `Active` / `Paused` / `NoReaders` / `Stopped` — why a non-idle queue is not draining, which the limit cannot say |
| `IsEnabled` | Property | `true` while queue is active |
| `QueueTasks` | Property | Total tasks in progress + queued |
| `ConcurrencyLimit` | Property | Current parallelism limit (mutable) |
| `MaxConcurrency` | Property | Absolute ceiling |
| `QueueCapacity` | Property | Bounded channel capacity |
| `AvailableCapacity` | Property | Free slots in the buffer (informational) |
| `ShutdownError` | Property | Exception that triggered shutdown, if any |

## Memory and lifetime

- Await each `EnqueueAsync` result exactly once. Pending writes can reuse a pooled source after consumption. To share the result, call `.AsTask()` once and share that task.
- `QueueCapacity` bounds buffered entries. Every pending `EnqueueAsync` with `Wait` also retains its input. Await writes as you produce them or bound the number of concurrent producers. Use `TryEnqueue` when the caller can handle a full queue immediately.
- `Observe` links a cancellable producer token to the reader for each running item. Use `Detached` only if accepted work should survive producer cancellation.
- A processor can receive a token shared across many items. Dispose registrations at the end of each item with `using var registration = token.Register(...)` to release captured payloads.
- A retiring reader still occupies a slot until its processor exits. Restoring the limit schedules replacements as slots become available. Readers start on the thread pool without inheriting the caller's execution context. Processor-local context flows across awaits. Pass correlation data explicitly.
- Register a singleton-safe processor. Resolve scoped dependencies inside a new scope per item. The builder rejects a previously registered scoped concrete processor. Enable DI scope validation for indirect dependencies.
- Shutdown timeouts must be positive and at most 4,294,967,294 ms. Force-cancel accounts for token callbacks in its wait and limits draining to the original pending count. A status callback runs synchronously and must return promptly.

## ⚠️ Important Notes

1. **Lifecycle**: registered as `Singleton` only. `AddSaWorkQueue` rejects `Scoped`/`Transient` with `ArgumentOutOfRangeException` — a scoped queue gives every resolution its own reader pool and its own copy of the buffer, which works right up until two scopes enqueue the same work.
2. **`StatusChanged` callback**: invoked synchronously, **on the reader's thread**. Raising `ConcurrencyLimit` schedules readers asynchronously, even with buffered items. No queue lock is held while it runs, so a handler may use the queue from another thread and wait for it. What it must not do is wait for the reader that is calling it: that reader is blocked on the handler. Avoid long-running operations inside. Handler exceptions are logged but not propagated.
3. Pass an `executionToken` to cancel accepted work.
4. **Thread safety**: all public members are thread-safe. Changing `ConcurrencyLimit` at runtime adjusts reader count without losing queued items.
5. **Idempotent shutdown**: `ShutdownAsync`, `Dispose`, `DisposeAsync` are safe to call multiple times.
6. **`ConcurrencyLimit = 0`**: pauses all processing (cancels all readers; in `Soft` mode the in-flight items are allowed to finish first). Restore a positive value to resume. While a **running** queue is paused with pending work, `WaitForIdleAsync` returns immediately (or throws `InvalidOperationException` with `failIfNoProgress: true`) — and a wait that was **already parked** is released when the pause happens, so arriving early is not a way to hang on a pool that no longer exists. The qualifier is load-bearing: a queue that was paused and *then* stopped reports `Stopped`, and the wait parks for the shutdown drain instead — that drain needs no reader, so a pause which is no longer the reason cannot be the answer. `QueuePaused` argues the point on its own: it tells the caller to raise `ConcurrencyLimit`, and on a stopped queue that assignment does nothing. Note an emergency loss of all readers (`ForceCancelReadersAsync`, `StopReader` faults) is **not** a pause, but the wait returns early there as well — the empty pool cannot drain on its own; re-arm `ConcurrencyLimit` to restore readers. Either early return is logged as a warning, because it is not the same answer as "idle". On the producer side, `EnqueueAsync` under the `Wait` strategy parks when the buffer is full — including while the queue is paused. Three things release it: a positive `ConcurrencyLimit`, a shutdown, and the caller's own `CancellationToken`. This is deliberate rather than a defect — parking is what bounds the producer, and refusing the item instead would turn a pause into data loss. Once the queue is **stopped or disposed**, assigning `ConcurrencyLimit` does nothing and the getter keeps reporting the limit the queue was stopped at — assigning 4 and reading back 4 would claim four readers that are never coming. Nothing is thrown: the assignment states an intent, and `IsEnabled` is the answer to "is there a pool to resize" for callers that need one to ask.
7. **`ForceCancelReadersAsync`** interrupts readers. Set a positive `ConcurrencyLimit` to resume.
   **The buffer is dropped only when the call actually stopped a reader.** A paused queue (`ConcurrencyLimit = 0`), or one whose readers are already unwinding, has nothing to cancel — so it also has nothing to discard: the accepted items stay queued, `QueueTasks` keeps counting them, and a re-armed pool finishes them. An emergency stop is a statement about the pool, not permission to empty the queue.
   **One exception:** if `ForceCancelReadersAsync` is given a `timeout` and it elapses (or its `ct` is cancelled), the buffer is **kept** — nobody rejected those items, and a re-armed pool can still take them. A warning is logged, the exception is rethrown so the caller knows the wait expired, and `IsIdle()` stays `false` until the buffer is drained. A `WaitForIdleAsync` that gives up for this reason also logs a warning naming the cause — including a wait that was already parked when the timeout expired — so it never contradicts `IsIdle()`.
8. **Processor sources**: the processor comes from the builder — `UseProcessor<TProcessor>()` (registered in the container if absent), `UseProcessor(instance)` or `WithProcess(delegate)` — with a fallback to an `ISaWork<TInput>` you register by hand, so a bare `AddSaWorkQueue<TInput>()` also works. A queue with no processor at all fails the first resolve with an `InvalidOperationException` naming both options. Callbacks that need services from the container go through the builder's `Configure((sp, opts) => ...)` escape hatch, which runs at resolve — capture only singletons there: the queue is a singleton, so a captured scoped service would live forever.
9. **`EnqueueAsync` return value**: `ValueTask<bool>` — `false` only in `Skip` mode with a full buffer (the item is dropped and reported as `Skipped` via `StatusChanged`). A stopped/disposed queue always throws; the exception is carried by the `ValueTask` and surfaced by `await`.
10. **`AvailableCapacity`**: informational only — free slots in the buffer. It does not affect `IsIdle()`.
11. **Never from inside `Execute`**: do not call `ShutdownAsync`, `ForceCancelReadersAsync`, or `Dispose`/`DisposeAsync` from within your `ISaWork<TInput>.ExecuteAsync` implementation: the calling reader is one of the tasks those methods wait for, so the call blocks for the full `ShutdownTimeout` (30 s by default) before returning. Hand the work off to a background task instead (e.g. `Task.Run`).
12. **Options validation**: the `SaWorkQueueOptions<TInput>` primary constructor is public, so its arguments bypass the `With*` guards; the `SaWorkChannel<TInput>` constructor re-validates and throws `ArgumentOutOfRangeException` before creating the channel — `ConcurrencyLimit` ≥ 0, `QueueCapacity` ≥ 1, `MaxConcurrency` ≥ 0, positive `ShutdownTimeout`, and the four strategy enums (`EnqueueStrategy`, `ProducerCancellation`, `ReaderCancelMode`, `ReaderCancellationOrder`) must be *defined* values: an undefined one would otherwise fall through to a default arm and quietly become `Skip`, `Hard` or `Lifo`. The same rules reach configuration earlier through `SaWorkQueueSettingsValidator`, which reports them as an `OptionsValidationException` — at host start (`ValidateOnStart()`) or on the first queue resolve — instead of an `ArgumentOutOfRangeException`. `MaxConcurrency = 0` and `null` both mean "processor count" (the same thing `WithMaxConcurrency(0)` produces); a negative value has no meaning and is rejected. Assigning a negative `ConcurrencyLimit` after construction throws too — a silent clamp to 0 would produce a permanently paused queue that still reports `IsEnabled == true`. Only a *positive* value above `MaxConcurrency` is clamped, not rejected.

## Features

| Feature | Description | Details |
|---------|-------------|---------|
| **Concurrency limiting** | Control the number of simultaneously executing tasks via `ConcurrencyLimit` | [Concurrency & Scaling](Concurrency.md#concurrency--scaling) |
| **Dynamic scaling** | Change the limit at runtime: `queue.ConcurrencyLimit = newLimit` | [Concurrency & Scaling](Concurrency.md#concurrency--scaling) |
| **Back-pressure** | `BoundedChannel` — `EnqueueAsync` strategy when the buffer is full: `Wait` (default, blocks) • `Skip` (returns `false`) • `Throw` (`SaWorkQueueFullException`); plus non-blocking `TryEnqueue` and batch `EnqueueManyAsync` | [Enqueue Strategies](Backpressure.md#enqueue-strategies) |
| **Reader cancellation order** | `Lifo` • `Fifo` • `RoundRobin` • `Random` — choose which readers are cancelled when the limit is decreased | [Reader Cancellation Order](Concurrency.md#reader-cancellation-order) |
| **Cancel modes** | `Hard` (default) or `Soft` — how in-flight work is treated when readers are removed at runtime | [Reader Cancel Modes](Concurrency.md#reader-cancel-modes) |
| **DI integration** | `AddSaWorkQueue<TInput>` with an `IWorkQueueBuilder` (processor + callbacks) and settings bound from `appsettings` via `Microsoft.Extensions.Options` | [Quick Start](Registration.md#quick-start) |
| **Safe shutdown** | `ShutdownAsync`, `DisposeAsync` — idempotent and thread-safe | [Important Notes](#-important-notes) |
| **Error strategies** | Per-item fault handling: `Continue`, `StopReader`, or `ShutdownQueue` | [Error Strategies](Backpressure.md#error-strategies) |
| **Status callbacks** | Track item lifecycle: `Running` → `Completed` / `Faulted` / `Cancelled` / `Aborted` / `Skipped` | [Status Lifecycle](Backpressure.md#status-lifecycle) |
| **Pool observability** | `PoolState` names why a non-idle queue is not draining — paused on purpose, lost every reader, or stopped — which the published numbers cannot say | [Pool Observability](Concurrency.md#pool-observability) |
| **Emergency stop** | `ForceCancelReadersAsync` stop the reader pool without stopping the queue; the buffer is dropped unless the wait times out | [Important Notes](#-important-notes) |

## Result queue

`ISaWorkChannel<TInput, TResult>` returns a distinct `Task<TResult>` for each
`ExecuteAsync(input, startTimeout, cancellationToken)`. Construct `SaWorkChannel<TInput, TResult>`
with a `Func<TInput, CancellationToken, Task<TResult>>` processor and optional
`SaWorkQueueSettings` and `TimeProvider`. Settings are read at construction. For DI
register a singleton factory and dispose the provider asynchronously.

| Event | Outcome |
|---|---|
| Processor returns or fails | Its value or original exception. Other requests continue |
| Full buffer with `Throw` or `Skip`, or too many pending writers with `Wait` | `SaWorkQueueFullException`. No placeholder result |
| Start deadline expires | `TimeoutException`. The processor never runs for this request |
| Caller cancels before start | Canceled task with the caller token, even while paused |
| Caller cancels during execution | Signal the processor and await its exit. Cancellation preserves the caller token |
| New request after shutdown or disposal | `InvalidOperationException` |

A finite `startTimeout` must be positive and at most 4,294,967,294 ms. Null and
`Timeout.InfiniteTimeSpan` disable it. Admission and time in the buffer share one
deadline. The timer is disarmed when processing starts. Result requests always observe
caller cancellation regardless of the regular queue's `ProducerCancellation` setting.
If the processor ignores cancellation and returns a value, that value wins.

The pool supports `ConcurrencyLimit` (zero pauses processing), `PoolState`, `IsEnabled`,
`QueueTasks`, `AvailableCapacity` and `WaitForIdleAsync`. Cancellation or timeout before
start releases the caller immediately. An abandoned entry already buffered still counts
towards capacity until a reader skips it or shutdown drains it. A paused queue can
therefore stay full. Await the task from `ExecuteAsync` to observe a specific result.

`ShutdownAsync` and `DisposeAsync` close admission, cancel pending calls including blocked
writers and request cancellation of active work. All accepted calls settle by the time
shutdown returns. If a processor fails to exit within `ShutdownTimeout` (default 30 seconds),
its call fails with `TimeoutException`. **The processor itself may still be running**.
Obtain separate confirmation of its exit before reusing its streams or buffers.
To finish all work normally, stop submitting requests and call
`WaitForIdleAsync(failIfNoProgress: true)` before shutdown.

### Reader control

Use `ISaWorkQueueControl` to change `ConcurrencyLimit` up to `MaxConcurrency` without
knowing the input and result types. `PauseProcessing()` sets the limit to zero.
Admission remains open subject to capacity, and start deadlines keep running.
With `ReaderCancelMode = SaReaderCancelMode.Soft`, readers finish their current items.
With `Hard` (the default), they receive a cancellation signal. Pause returns without
waiting for readers to exit. `ResumeProcessing()` restores the last positive limit,
or one reader for an initially paused queue. It leaves active and stopped queues unchanged.

`new SaWorkQueueGroup([a, b])` snapshots the queues and ignores duplicate references.
Pause and resume apply to each queue in turn, preserving each pool's settings.
`ShutdownAsync()` starts all shutdowns and waits for them together. Concurrent shutdown
calls on one queue share a task. Each owner remains responsible for `DisposeAsync()`.

Each request holds its input and completion source together. The processor completes
that request directly without comparing inputs or looking up keys.
Use [the --results benchmark](../../../Benchmarks/Sa.Utils.WorkQueue.Benchmarks/Readme.md)
to measure allocations.

### Batch results

`ExecuteManyAsync(ReadOnlyMemory<TInput> inputs, TimeSpan? startTimeout = null, CancellationToken cancellationToken = default)`
returns a `Task<TResult[]>` in input order. An empty batch on an enabled queue yields
an empty array. Keep the input memory unchanged until completion. Memory use is linear
in batch size.

- With `Wait`, each batch needs at most one pending writer. Submission advances as soon
  as each item is admitted. Readers share the pool limit. Each start deadline begins
  when submission of that item starts.
- A processor failure or an already admitted item's timeout leaves submission and
  concurrency unchanged. The method waits for all results. Failure yields no partial
  array. Use individual `ExecuteAsync` calls to observe independent outcomes.
- Admission failure stops submission, cancels unstarted batch requests and waits for
  active calls to settle before reporting the admission error. Completed effects remain.
  Abandoned entries occupy buffer space until read or drained. Caller cancellation also
  signals active processors. The usual `ShutdownTimeout` applies during shutdown.
