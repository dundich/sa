# Delivery

[Русский](Readme-ru.md)

[← Sa.Outbox](../Readme.md)

Follow one message from rent to confirmation. The status set by the handler determines whether the message is complete or eligible for another attempt.

## Overview

This folder contains the entire outbox **delivery** (consume) side: from the hosted job that wakes a consumer group up, down to the per-message status bookkeeping and the retry/DLQ decisions. It is storage-agnostic — the SQL lives in `Sa.Outbox.PostgreSql`, and this folder only talks to `IOutboxDeliveryManager` / `IOutboxContextFactory`.

The whole pipeline is three layers:

| Layer | Type | Responsibility |
|---|---|---|
| Loop | `DeliveryProcessor` | Iterates tenants until the backlog drains or the iteration budget runs out |
| Tenant pass | `DeliveryTenant` | Rents a batch, keeps it locked, hands it to the consumer, writes results back |
| Message | `DeliveryCourier` | Invokes the consumer, converts exceptions into statuses, applies the acceptance policy |

## The delivery pipeline

1. **`DeliveryJob<TMessage>.Execute`** resolves `OutboxConsumerSettings` from `IOutboxConsumerManager` by job name and calls `IDeliveryProcessor.ProcessMessages`. A missing registration is a hard error, not a silent no-op. After the run it reports the handled count to the group's `OutboxIdleState`, which the adaptive timing reads on the next iteration (see *Empty-queue back-off* below).
2. **`DeliveryProcessor.ProcessMessages`** runs the greedy loop. Each iteration: optionally delay `IterationDelay`, process every tenant, then ask `ShouldContinueProcessing`. When the group is `Paused` the loop waits 5 s and returns instead of polling.
3. **`DeliveryTenant.ProcessInTenant`** uses the same `DeliveryBatchReader` as the manual `IOutboxReader<TMessage>`. The reader builds the filter, bounds the batch size, rents an `ArrayPool` buffer and calls `RentDelivery`. A nonempty `DeliveryBatch<TMessage>` renews the lease until `ReturnDelivery` finishes or the batch closes without confirmation.
4. **`DeliveryCourier.Deliver`** calls the consumer, converts a thrown exception into `Warn` + backoff — unless the cycle itself was cancelled, which is rethrown (see *Cancellation*) — then runs `PostHandle` — see below.
5. **`DeliveryBatch<TMessage>`** persists outcomes after `DeliveryCourier` returns. For manual reads, `AckAsync` applies `PostHandle` before writing. Both paths count unconfirmed messages, and a partial write also raises an exception for the manual caller.

Tenants are processed sequentially when `PerTenantMaxDegreeOfParallelism == 1` (the default) and via `Parallel.ForEachAsync` otherwise; `-1` means "one per CPU". Each tenant pass gets its own linked `CancellationTokenSource` armed with `PerTenantTimeout`.

## Status acceptance policy

Statuses form an HTTP-like scale, and every decision is made on **two independent axes**: whether a task may be rented at all, and whether the outcome counts as a successful delivery.

### 1. Which statuses are eligible for delivery

`LockAndSelectStatusCodes` in `SqlOutboxBuilder` lists exactly five:

| Code | Status | Meaning |
|---|---|---|
| 0 | `Pending` | Freshly published message |
| 100 | `Processing` | Expired lease — a worker died mid-flight, so the task is picked up again |
| 103 | `Postpone` | Deferred by the consumer |
| 104 | `Retry` | Explicit retry requested by the consumer |
| 400 | `Warn` | Threw, waiting for its backoff to elapse |

Everything ≥ 500 is terminal. So is the whole 2xx range: once a consumer has accepted a message, it is out of the game. On top of the status, a task is only rented when `task_lock_expires_on < @to` (the lease has run out) and `msg_created_at >= @frm` (inside the lookback window).

### 2. Who sets what

| Situation | Status | Set by |
|---|---|---|
| Consumer never touched the message | `Ok` (200) | `PostHandle` — implicit success |
| Consumer called `Ok` / `Created` / `Accepted` / `Ok203` / `NoContent` / `Aborted` | 200–299 | consumer |
| Consumer threw an exception | `Warn` (400) + backoff | `HandleError` — **not** a cancellation of the cycle, which is rethrown (see *Cancellation*) |
| Consumer called `Warn(ex, message, postpone)` | 400 + its own delay | consumer |
| `Attempt + 1 > MaxDeliveryAttempts` while the status is `Warn` | `MaximumAttemptsError` (508) | `PostHandle` |
| Consumer called `Error` / `Error501`…`Error507` | 500–507 | consumer |
| Consumer called `Postpone(delay)` / `Retry(delay)` | 103 / 104 + delay | consumer |

### 3. The `PostHandle` rules

Order matters here, and it is load-bearing:

1. **`IsAttemptsError` → 508, checked first.** It requires a warning state (400–499) *and* `Attempt + 1 > MaxDeliveryAttempts`. This check must run **before** the "already handled" short-circuit, otherwise a 400 status would never reach the DLQ and the message would be retried forever.
2. **Status is not `Pending` → leave it alone.** The consumer's decision is final.
3. **Still `Pending` → `Ok()`.** The consumer set no status and threw nothing, so the delivery succeeded implicitly.

`IsAttemptsError` is `Code.IsWarning() && DeliveryInfo.Attempt + 1 > maxDeliveryAttempts`. The `+ 1` is because the attempt counter in the database has not been incremented yet for the failure being processed.

### 4. Consequences worth remembering

- **`MovedPermanently` (301) is not a success range member.** It sits outside `IsSuccess()` (200–299), yet also outside `IsWarning()` and `IsError()`. So it is terminal, is not retried, and is *not* written to the error log. Choosing it is an explicit statement that the message needs a different consumer. It still counts towards the handled-message count.
- **`Postpone` (103) deliberately does not consume an attempt.** `SqlFinishDelivery` increments `delivery_attempt` with `CASE WHEN 103 <> code THEN 1 ELSE 0 END`. This is by design: postponement is fully controlled by the consumer, which decides when — and whether — to give up. `MaxDeliveryAttempts` therefore applies to failures (`Warn`), not to deferrals. Everything else, including a deferral expressed as `Warn`, burns an attempt. If a consumer postpones indefinitely, the dead-lettering decision belongs to that consumer: it must eventually call `Error`/`Error5xx` (terminal) or start failing, at which point `MaxDeliveryAttempts` takes over.
- **The lease is `result.CreatedAt + PostponeDelay`.** On success `PostponeDelay` is zero, but the status is no longer rent-eligible, so it does not matter. For `Warn` with backoff the lease is held for exactly the backoff duration, which is what prevents a second worker from grabbing the same task.
- **Only 5xx reaches the error log.** `GetErrors` filters on `Exception != null && DeliveryResult.Code.IsError()`, so a transient `Warn` no longer writes an `__error$` row or sets `task.error_id`.
- **`Warn` without an explicit delay retries after the batching window, not after a backoff.** `PostponeDelay` defaults to zero, so a consumer that calls `Warn(ex)` and forgets the delay gets no exponential backoff at all — the task simply becomes eligible again once `ToDate = now - BatchingWindow` moves past it. Always pass the delay (or let the courier compute it by throwing).
- **Critical exceptions are not swallowed.** `Deliver` catches with `when (!ex.IsCritical())`. An OOM / StackOverflow escapes before `PostHandle` runs, the lease is left in place until its TTL expires, and the message is picked up again. Repeating is preferable to writing garbage from a dying process.

### 5. What is reported outward

A tenant pass returns a plain `int` — the number of messages the pass handled. There is no "succeeded" counterpart on purpose: `ShouldContinueProcessing` is driven by that count, and a batch whose messages all ended up in `Warn` or the dead letter is still drained work. A success tally would make a fully failed batch indistinguishable from an empty queue and stop the loop. `ProcessMessages` returns the accumulated count, so it reports handled volume, not successful deliveries.

The split is deliberate: a batch where every message failed still has `Processed > 0`, so the greedy loop keeps draining the backlog instead of mistaking a fully-failed batch for an empty queue.

## Guides

- [Cancel delivery and renew leases](Cancellation.md)
- [Control polling and consumer groups](Polling.md)
- [Pipeline files and DI registration](Internals.md)
