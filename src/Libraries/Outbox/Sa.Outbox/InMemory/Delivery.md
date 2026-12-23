# Retries, cancellation and internals

[← InMemory: the reference provider](Readme.md) · [Русский](Delivery-ru.md)

## Behaviour

| Aspect | Behaviour |
|---|---|
| Storage | `Dictionary<long, record>` + a per-`(tenant, part, payload type)` ordered index |
| Claiming | in-process lease with `LeaseExpiresAt`; an expired lease is rentable again |
| `Postpone`/`Retry` delay | honored through `AvailableAt` |
| Attempt counter | advanced on `Retry`/`Warn`, not on `Postpone` |
| PublishBatchAsync transaction | none — a non-null context throws `NotSupportedException` |
| Capacity | `InMemoryOutboxSettings.Capacity`; overflow throws `OutboxException`, default unlimited |
| Durability | **none** — a process restart loses every message |
| Cross-process delivery | **no** — one provider instance serves one process |
| Health / warm-up | none; a missing check is reported healthy |
| Poison policy | none — the status and message stay on the record |
| Declared capabilities | `TenantDetection`, `LockExtension`, `Postponement` |

## Cancellation and retries

This provider is where the whole cancellation story fits in about forty lines, so it doubles as the
readable reference for the two real ones. The pipeline-level rules — how a shutdown is told apart
from a consumer's own timeout, `PerTenantTimeout`, the at-least-once duplicate window — live in
[`../Delivery/Readme.md`](../Delivery/Cancellation.md#cancellation).

- **PublishBatchAsync is all-or-nothing per chunk.** `InMemoryOutboxBulkWriter` checks the token once, after
  the empty check; `Insert` is then a single mutation under the store lock. A token cancelled before
  that check stores nothing; one cancelled after it is not observed, because the rest of the call is
  synchronous. A publish larger than `MaxBatchSize` is still split into chunks by the core, so a
  cancellation between chunks keeps the chunks already inserted.
- **A cancelled pass leaves the lease, not a lost message.** `ReturnDelivery` is never called, so the
  records keep `Processing`, their `TransactId` and `LeaseExpiresAt`. Once the lease expires
  (`LockDuration`, 10 s by default) `Rent` treats them as rentable again.
- **Cancellation spends no attempt.** `Attempt` is advanced only by `Return`, and only for
  `Retry`/`Warn`, so a cancelled pass leaves the retry budget untouched — the opposite of Redis, where
  the rent itself is the counter.
- **No extra batching window.** A re-rented record and a `Warn` with zero delay become rentable as
  soon as `LeaseExpiresAt`/`AvailableAt` allows; PostgreSQL additionally requires
  `lock_expires_on < now - BatchingWindow`. The message's own `CreatedAt` must still be older than
  `ToDate = now - BatchingWindow` to be selected at all.
- **A stale outcome cannot settle a re-rented message.** `Return` drops every outcome whose
  `RentGeneration` (the second half of the rent token) or `TransactId` no longer matches the record,
  so a pass that comes back late — a consumer that swallowed the cancellation, for instance — cannot
  acknowledge a message another pass has taken.
- **A lost lease is reported, not hidden.** `ExtendDelivery` returns `0` once the lease expired or
  was taken over; the core reads that as a lost lock and re-delivers the message from its new owner.

> The store is process-local: a restart loses the messages themselves, so none of the above survives
> the process. Within its lifetime, cancellation only moves work in time.

## File map

| File | Responsibility |
|---|---|
| `InMemoryOutboxStore.cs` | The whole storage: an id map, a per-`(tenant, part, payload type)` ordered index, leases and the rent generation |
| `InMemoryOutboxBulkWriter.cs` | `IOutboxBulkWriter` — one method: serialize the batch, append it |
| `InMemoryOutboxDeliveryManager.cs` | `IOutboxDeliveryManager` — rent records, write the outcomes back, extend leases |
| `InMemoryOutboxTenantDetector.cs` | `IOutboxTenantDetector` — tenants that still hold deliverable messages |
| `InMemoryOutboxRecord.cs` | One stored message: payload plus status, attempt counter, lease and owner |
| `InMemoryOutboxSettings.cs` | `Enabled` and `Capacity`; deliberately nothing else |
| `Setup.cs` | `AddSaOutboxUsingInMemory` — descriptor, capabilities and the three contracts |
