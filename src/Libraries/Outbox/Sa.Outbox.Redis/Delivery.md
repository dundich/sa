# Claim pending entries and retry

[← Sa.Outbox.Redis](Readme.md) · [Русский](Delivery-ru.md)

## Delivery: the algorithm

```
Sa.Schedule job  (one per consumer group, Interval / InitialDelay / IdleMaxInterval)
  └─ DeliveryJob<TMessage>
      └─ DeliveryProcessor        loop: MaxProcessingIterations, IterationDelay
          ├─ SMEMBERS sa:outbox:tenants  → tenant ids
          └─ per tenant (sequential or PerTenantMaxDegreeOfParallelism)
              └─ DeliveryTenant.ProcessInTenant
                  ├─ filter: PayloadType=Name, TenantId, Part, ConsumerGroupId, TransactId,
                  │          FromDate = now - LookbackInterval, NowDate = now
                  ├─ batch size = clamp(batcher.CalculateBatchSize, 0, MaxBatchSize)
                  ├─ RentDelivery            ← XAUTOCLAIM / XPENDING / XREADGROUP  (below)
                  ├─ LockRenewer             → ExtendDelivery every LockRenewal (XCLAIM JUSTID)
                  ├─ IBatchConsumer<TMessage>.Consume(...)  → context.Ok()/Warn()/Retry()/Error()…
                  ├─ ReturnDelivery          → XACK | leave pending | poison handler + XACK
                  └─ return contexts to the pool
```

1. The scheduler starts one `DeliveryJob<TMessage>` per consumer group. Its period is `Interval`,
   stretched by adaptive back-off on empty queues up to `IdleMaxInterval`; `Paused` skips the cycle.
2. `DeliveryProcessor` snapshots `OutboxConsumerSettings` once per run, reads the tenant list and
   repeats the loop while the previous iteration processed something, up to `MaxProcessingIterations`
   (with `IterationDelay` between iterations). Tenants run sequentially or in parallel according to
   `PerTenantMaxDegreeOfParallelism`.
3. `DeliveryTenant` builds the `OutboxMessageFilter` (the payload type is the same simple name used
   at publish), asks `IDeliveryBatcher` for the batch size and calls `RentDelivery`.
4. `RentDelivery` fills the buffer (details below). Everything it returns is already in the group's
   PEL under `sa:outbox:{TransactId}`.
5. While the consumer works, `LockRenewer` calls `ExtendDelivery` every `LockRenewal`, resetting the
   idle clock so a long batch is not stolen.
6. `ReturnDelivery` applies the outcome: `XACK` on success, verify ownership on retryable results (the entry
   stays pending), poison handler + `XACK` on permanent failure.

### Rent: one poll

1. `XGROUP CREATE … MKSTREAM` on first use (a `BUSYGROUP` reply is fine), at the position selected
   by `ConsumeSettings.StartFrom` (`Lookback` = `FromDate`, `Beginning` = `0-0`, `Now` = `$`). The
   start position only matters when the group is created; changing it later does not move it.
   On `NOGROUP` the provider invalidates the cache entry and retries the rent once, creating
   the group using the current `StartFrom`. Deleting a group loses its cursor. `Beginning`
   can replay retained entries, while `Now` skips entries published before recovery.
2. `XAUTOCLAIM <group> <consumer> <PendingClaimIdle> <cursor>` walks the PEL page by page and claims
   entries idle for at least `PendingClaimIdle` (10 minutes by default). The `NextStartId` of the
   result is passed to the next call, so one poll scans the whole PEL without revisiting entries.
   The provider reserves the consumer name prefix `sa:outbox:` and uses `sa:outbox:{TransactId}`.
   It removes the empty consumer after the last acknowledgement. Every 64 polls it also
   removes empty consumers with this prefix. The check and removal are atomic and require
   `XINFO CONSUMERS` and `XGROUP DELCONSUMER`. Legacy names without the prefix remain in Redis.
   Their pending entries can still be reclaimed.
3. `XPENDING` reads the delivery counter of the claimed ids. An entry whose counter exceeds
   `ConsumeSettings.MaxDeliveryAttempts` is handed to `IRedisOutboxPoisonHandler` and acknowledged
   on acceptance. If cancellation interrupts this step, fresh entries remain unread.
4. Remaining slots are filled with `XREADGROUP … >` — entries no group member has read yet
   (`deliveryCount = 1`, `Attempt = 0`).
5. Each entry becomes an `IOutboxContextOperations<TMessage>`: `OutboxId` is the stream id packed
   into a `Guid`, `TaskId` is derived from the same pair, `Attempt = deliveryCount - 1`, payload is
   deserialized with the core `IOutboxMessageSerializer` (`Sa.Outbox.Serialization`; the default is UTF-8 JSON).

`IOutboxContext.TraceId` is read from the entry's `x` field: the id the publish side supplied (or
the outbox generated), stable across reclaims and redeliveries. An entry written before the field
existed reports `Guid.Empty`. Redis has no trace lookup of its own — unlike the PostgreSQL tracker,
the provider offers no `GetByTraceIdAsync`; after the entry leaves the delivery path the id is only
available to the poison handler (`RedisOutboxPoisonMessage.TraceId`) and in the stream body via
`XRANGE`.

Malformed JSON, a null deserialization result or an invalid creation timestamp sends the raw
payload to the poison handler. The provider renews the lease while the handler runs. After
poison handling, or when rent takes at least one renewal interval (about a third of
`PendingClaimIdle`), the provider refreshes healthy leases and excludes reclaimed entries.

### Finish: appending the outcome

- success (`Ok`, `Created`, `301`, …) → `XACK`;
- `Postpone`/`Retry`/`Warn`/`Pending` → the entry stays pending and is claimed
  again after `PendingClaimIdle`;
- `Error`/`Error5xx`/`MaximumAttemptsError` → poison handler, then `XACK`.

`Postpone`/`Retry` do not carry a due date here: the stream-only model has no per-entry timer, so the
retry granularity is `PendingClaimIdle`.

Finish, renewal and automatic trimming require Redis permissions for `EVAL` and `EVALSHA`. A Lua script checks
ownership with `XPENDING` and applies `XACK` or `XCLAIM JUSTID` atomically per page.
Entries reclaimed by another worker are skipped. The poison handler runs before acknowledgement
and must tolerate repeated calls when ownership changes.

On a permanent consumer failure the provider checks ownership and reads the original bytes
using `XRANGE`. This requires the Redis `XRANGE` permission. Mutating the deserialized object
does not change the payload received by the poison handler.

A local poison handler timeout leaves that entry pending and allows the other messages
to proceed. Cancellation of the delivery pass stops the batch.

When retention is enabled, one Lua script reads the groups and their pending entries
and executes `XTRIM MINID`. Every group created before the script runs participates in the calculation.

If any lease is lost during processing, Outbox cancels the consumer token and skips
confirmation of the batch. Consumers should honor cancellation and tolerate redelivery.

### Extend: keeping a batch alive

`XCLAIM <stream> <group> <consumer> 0 <id> JUSTID` for the call's pending entries: it resets their
idle time without incrementing the delivery counter.

`DeliveryInfo.Attempt` is the pending entry's delivery count minus one: `0` on the first rent, `1`
after the first reclaim, and so on. The provider hands an entry to the poison handler once its
delivery count exceeds `ConsumeSettings.MaxDeliveryAttempts`; the consumer-level
`MaxDeliveryAttempts` still applies to outcomes reported through `ReturnDelivery`, exactly as in the
PostgreSQL provider.

`OutboxId` is the stream id packed into the 16 bytes of a `Guid` (8 bytes of milliseconds + 8 bytes
of sequence, big-endian); `TaskId` is derived from the same pair. There is no Guid → stream-id
index — use `PayloadId` for the business key.
