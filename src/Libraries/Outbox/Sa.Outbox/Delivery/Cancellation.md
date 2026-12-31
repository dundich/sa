# Cancel delivery and renew leases

[← Delivery](Readme.md) · [Русский](Cancellation-ru.md)

## Cancellation

Cancellation is a **stop, not an outcome**. `IDeliveryProcessor.ProcessMessages` throws
`OperationCanceledException` carrying the caller's token — a cancelled cycle is never reported as an
empty one — and the tenant pass stops **without writing any status**.

### Where a stop is told apart from a failure

Two filters, both deliberate:

1. **`DeliveryCourier.Deliver`** rethrows `OperationCanceledException` when the cycle's own token is
   cancelled, *before* `HandleError` can turn it into `Warn`. Without that filter a host shutdown was
   converted into `Warn(backoff)` for every untouched message — burning a delivery attempt per
   message and, at `MaxDeliveryAttempts`, dead-lettering a batch that was never attempted.
2. **`DeliveryProcessor.ProcessTenantWithTimeout`** absorbs an `OperationCanceledException` **only
   when the cycle's own token is not cancelled** — that is the linked `PerTenantTimeout` source — and
   rethrows otherwise. The sequential tenant loop also checks the token between tenants, so a stop
   never opens another tenant's rent.

Both rethrow with the caller's token (`new OperationCanceledException(ex.Message, ex, cancellationToken)`):
`Sa.Schedule` recognises a stop by `ex.CancellationToken == cancellationToken` and ends the run
silently, while a consumer-internal linked token would read as a job failure and trip the error policy.

A cancellation raised by the consumer **itself** (its own timeout, its own linked source) while the
cycle is alive is a real failure of that attempt and keeps the old behaviour: `Warn` + backoff.

### What happens to the batch

Scheduled handlers share a token for the rented batch. The pipeline cancels it on host shutdown,
tenant timeout, lease loss or batch completion, including successful confirmation. The token remains
readable after delivery. Finish all work with borrowed contexts before returning from the handler.

`ReleaseMessagesAsync` is never reached, so nothing is written and nothing is acknowledged. The messages
stay rented and are re-delivered by a later pass — **cancellation delays work, it does not drop it**.

| | Message | Attempt counter | Retried after |
|---|---|---|---|
| PostgreSQL | stays `Processing` with the cancelled pass's `task_transact_id` | **not spent** — `delivery_attempt` is incremented only by `SqlFinishDelivery` | `task_lock_expires_on < now - BatchingWindow`, i.e. roughly `LockDuration + BatchingWindow` (13 s by default) |
| Redis | stays in the group's pending entries list (PEL) | **spent** — Redis counts a delivery when the entry is handed to a consumer (`XREADGROUP`/`XAUTOCLAIM`), and that is the only counter the provider has | `PendingClaimIdle` (10 min by default), via `XAUTOCLAIM` |

The Redis asymmetry is worth planning for: a host restarted in the middle of long batches spends one
attempt per batch, so cancellations alone can reach `MaxDeliveryAttempts` (Redis-side, default 5) and
send the message to the poison handler. Raise it, or lower `PendingClaimIdle`, if restarts are
frequent. PostgreSQL is immune: a cancelled pass costs latency, never attempts.

Messages that already have a persisted status (`Warn`, `Postpone`, `Retry`) are not affected by a
cancellation at all — lease and attempt counter live in the row, and the next pass picks them up on
their own schedule.

The same applies to `PerTenantTimeout`: its linked source fires, the pass is abandoned, statuses are
not written, and the batch is re-rented on a later poll with exactly the attempt accounting above.

### Lease renewal vs. release

Both scheduled delivery and manual readers wait for an in-flight renewal before starting
confirmation. During handling, renewing fewer rows than the batch contains signals lease loss
and cancels the consumer. During confirmation, the timer keeps running and renewal calls receive
`OutboxMessageFilter.IsReleasing = true`. Rows can already be locked or confirmed, so the final
write determines the number of messages still owned by the batch.

### The one visible side effect

A pass cancelled before `ReturnDelivery` commits leaves its batch to be re-delivered, so a message
that had already been handed to the external system once is handed over again. That is the ordinary
at-least-once window (crash, shutdown, stolen lease), not a new one: nothing is lost, and the consumer
has to be idempotent.

The two provider halves are pinned by tests: `DeliveryCancellationRetryTests` (PostgreSQL — no loss,
attempt untouched) and `OutboxRedisCancelledRentTests` (Redis — no loss, attempt spent).
