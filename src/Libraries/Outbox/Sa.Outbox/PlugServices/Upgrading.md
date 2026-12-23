# Migrate a provider to the 0.18 contract

[← PlugServices: the provider plug point](Readme.md) · [Русский](Upgrading-ru.md)

## Contract simplification (major 0.18)

## Why

The current contracts carry two API generations at once:

- `IOutboxBulkWriter` has four overloads, and **only the legacy one is abstract** — the "simple"
  implementation silently goes through an allocating adapter while the fast path is optional.
  `OutboxMessage<T>` (payload + part wrapper) exists both in publishing and inside the delivery record.
- A rent has no slot for the provider's own identity: Redis packs the stream id into the `Guid
  OutboxId`, PostgreSQL reads `TaskId`/`DeliveryId` from `DeliveryInfo` — the contract never states
  what a provider needs to return a message to the right storage row.

This major removes both layers.

## Breaking changes

| Before | After |
|---|---|
| `InsertBulk(batch, ct)` + `InsertBulk(batch, context, ct)` + two legacy `InsertBulk(ReadOnlyMemory<OutboxMessage<T>>, …)` overloads | one abstract `InsertBulk(batch, context, ct)` + a context-less convenience overload |
| `OutboxMessage<T>(PayloadId, Payload, PartInfo)` | removed; publishing uses `OutboxMessageBatchItem<T>` |
| `OutboxDeliveryMessage<T>(OutboxId, OutboxMessage<T> Message, DeliveryInfo)` | `OutboxDeliveryMessage<T>(OutboxId, PayloadId, Payload, PartInfo, DeliveryInfo, RentToken)` |
| rent identity implicit in `OutboxId` / `DeliveryInfo` | explicit `OutboxRentToken(long Key, long SubKey)`, exposed to the provider as `IOutboxContext.RentToken` |
| "context not supported" thrown by the provider at runtime | `OutboxMessagePublisher` checks the `PublishContext` capability before calling the writer |

## Publishing

```csharp
public interface IOutboxBulkWriter
{
    ValueTask<ulong> InsertBulk<TMessage>(
        OutboxMessageBatch<TMessage> batch,
        object? context,
        CancellationToken cancellationToken = default);

    ValueTask<ulong> InsertBulk<TMessage>(
        OutboxMessageBatch<TMessage> batch,
        CancellationToken cancellationToken = default)
            => InsertBulk(batch, context: null, cancellationToken);
}
```

- One abstract method: a provider must implement the fast batch path.
- `context` stays `object?` (a typed context is a separate topic); with `context != null` and no
  `PublishContext` capability the publisher throws `NotSupportedException` naming the provider
  **before** any write.

## Delivery and the rent token

```csharp
public readonly record struct OutboxRentToken(long Key, long SubKey = 0)
{
    public static OutboxRentToken None => default;
    public bool IsNone => Key == 0 && SubKey == 0;
}

public readonly record struct OutboxDeliveryMessage<TMessage>(
    Guid OutboxId,
    string PayloadId,
    TMessage Payload,
    OutboxPartInfo PartInfo,
    OutboxTaskDeliveryInfo DeliveryInfo,
    OutboxRentToken RentToken = default)
{
    public Guid TraceId { get; init; }
}
```

`TraceId` is the per-message id from the publish side: the caller-supplied value or a v7 `Guid`
generated at publish time. It is an `init` property rather than a positional parameter so an existing
provider's constructor call still compiles; a provider that does not read it simply reports
`Guid.Empty`.

- The provider fills the token on rent and reads it back from `IOutboxContext.RentToken` in
  `ReturnDelivery`/`ExtendDelivery` — no parsing of `OutboxId`, no side tables.
- Two 64-bit halves are exactly what addresses a row: PostgreSQL `(task_id, delivery_id)`, Redis
  `(stream ms, seq)`. Allocation-free.
- `IOutboxContextFactory.Create(delivery)` is unchanged: the token travels inside the delivery record.
- `OutboxId` remains the provider's public message identity (in Redis, the packed stream id as before).

## Provider migration

**PostgreSQL**

- `IBulkInsertMsgCommand`/`BulkInsertMsgCommand`: batch overloads only (tx / no-tx); the legacy
  `Execute(ReadOnlyMemory<OutboxMessage<T>>, …)`, `DistinctPartKeys` and legacy `WriteRows` are
  removed — a batch is always one part, so one advisory key is locked.
- `StartDeliveryCommand`: flat record, `RentToken = (TaskId, DeliveryId)`.

**Redis**

- `OutboxBulkWriter`: two overloads; the legacy part-grouping branch is removed.
- `RentDeliveryCommand`: flat record, `RentToken = (ms, seq)` from the stream id.
- `FinishDeliveryCommand`: the stream id is rebuilt from `context.RentToken` instead of `OutboxId`;
  `RedisStreamId.ToStreamId(Guid)` becomes unused.

## Versioning

- `Sa.Outbox`, `Sa.Outbox.PostgreSql` → **0.18.0**; `Sa.Outbox.Redis` → **0.2.0** (the provider is still in development).
- Third-party provider checklist: implement `InsertBulk(batch, context, ct)`; move to the flat
  `OutboxDeliveryMessage<T>`; fill `RentToken` on rent and use it on return.

## Tests

- core: a single abstract writer method; the publisher throws `NotSupportedException` for a context
  without the capability; `RentToken` reaches the context and comes back to the provider;
- PG: batch insert (one part), `(task, delivery)` token on return;
- Redis: `(ms, seq)` token, `XACK` by token, poison path unchanged;
- the existing PG/Redis integration suites stay green.
