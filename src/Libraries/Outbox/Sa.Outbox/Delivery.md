# Understand delivery and result codes

[← Sa.Outbox](Readme.md) · [Русский](Delivery-ru.md)

## Architecture

```
┌──────────────┐     PublishBatchAsync      ┌─────────────┐
│  Application │ ───────────────► │ outbox__msg$│
│              │                  │   (source)   │
│  IConsumer   │                  └──────┬──────┘
│              │                         │ RentDelivery (SKIP LOCKED)
│              │                         ▼
└──────────────┘               ┌─────────────┐
      ▲                        │    outbox   │
      └── Ack/Warn/Error ◄─────┤  (queue)    │
                               └─────────────┘
```

### Two lifecycle stages

| Stage | Description |
|-------|-------------|
| **Publication** | Messages are written to the outbox table inside the business operation's transaction via `IOutboxBulkWriter.InsertBulk()` |
| **Delivery** | Background jobs (`Sa.Schedule`) acquire locked messages, invoke consumers, update status |

> **Isolation.** Delivery jobs run in the Outbox's **own** named `Sa.Schedule` schedule under the
> scope key `OutboxScope.DefaultKey` (`"outbox"`), so they never share a schedule with the
> application's `AddSaSchedule()`. The PostgreSQL integration registers its
> `Sa.Partitional.PostgreSql` module under the same key. Both `AddSaOutbox` and
> `AddSaOutboxUsingPostgreSql` accept an optional trailing `scopeKey` argument — pass the same value
> to both to move the Outbox to a different scope. The reserved `"default"` key is rejected. A
> consumer group registered under a scope with no matching provider fails the host start with an
> explicit error instead of silently falling back to the default provider's storage.

Delivery internals — the greedy per-tenant loop, the status acceptance policy, cancellation and the
empty-queue back-off — live in [`Delivery/Readme.md`](Delivery/Readme.md). The provider contract,
registration and startup validation are described in
[`PlugServices/Readme.md`](PlugServices/Readme.md).

## Delivery Status Codes

Full set of HTTP-like status codes:

| Code | Status | Meaning |
|------|--------|---------|
| 0 | `Pending` | Stored, not yet delivered (set by the provider) |
| 100 | `Processing` | Rented by a worker (internal state, never set by a consumer) |
| 103 | `Postpone(TimeSpan)` | Deferred processing |
| 104 | `Retry(TimeSpan)` | Retry after the given delay, incrementing the attempt counter |
| 200 | `Ok()` | Successfully processed |
| 201 | `Created()` | Side-effect resource created |
| 202 | `Accepted()` | Accepted for async processing |
| 203 | `Ok203()` | Non-Authoritative Information |
| 204 | `NoContent()` | Processed, no data |
| 299 | `Aborted()` | Intentionally skipped |
| 301 | `MovedPermanently()` | Moved to another queue |
| 400 | `Warn(ex)` | Transient error → retry |
| 500 | `Error(ex)` | Permanent error |
| 501–507 | `Error501(ex)` … `Error507(ex)` | Permanent error |
| 508 | `ErrorMaxAttempts()` | Max attempts exhausted (set by the pipeline, not by a consumer) |

`Pending` and `Processing` are the storage-side states (`DeliveryStatusCode.Pending` / `.Processing`):
the provider writes them on publish and rent, and neither has an operation on
`IOutboxContextOperations<T>`.
