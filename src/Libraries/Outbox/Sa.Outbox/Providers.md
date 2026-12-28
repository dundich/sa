# Compare storage providers

[← Sa.Outbox](Readme.md) · [Русский](Providers-ru.md)

## Available Providers

| Use case | Provider | What to check |
|---|---|---|
| Local smoke test | [In memory](InMemory/Readme.md) | Restarting the process loses queued work. |
| Save an event with a business change | [PostgreSQL](../Sa.Outbox.PostgreSql/Readme.md) | Pass the same transaction to both writes. |
| Consume a Redis stream | [Redis](../Sa.Outbox.Redis/Readme.md) | Check retention and pending entries for slow groups. |

The core is provider-agnostic: the same `AddSaOutbox`, tenant/metadata registrations and consumer
declarations work on top of either package. Only storage and delivery mechanics differ.

### What both providers share

- The same contract: `IOutboxMessagePublisher`, `IBatchConsumer<TMessage>`, `OutboxConsumerSettings`,
  `IOutboxContextOperations<TMessage>` and delivery status codes.
- Ordering per `(tenant, part, payload type)` — never global.
- At-least-once delivery; consumers must be idempotent.
- Tenant isolation and a per-group lookback window.
- Payload identity is the simple type name (`typeof(TMessage).Name`), so two types with the same
  simple name from different namespaces share a channel/stream.
- The core owns batching, the delivery job, `LockRenewer`/`ExtendDelivery` and status interpretation;
  a provider implements `IOutboxBulkWriter`, `IOutboxDeliveryManager` and `IOutboxTenantDetector`,
  and registers them through `AddOutboxProvider` with a descriptor (name + capabilities).
- One serialization strategy: `IOutboxMessageSerializer` and the JSON fallback live in the core, so
  the same serializer is used by every provider (see *Serialization* above).
- The publisher uses `IOutboxIdGenerator` for fallback trace IDs. PostgreSQL assigns the message sequence during COPY.
- Permanent outcomes have a terminal path and a pluggable handler
  (`IPgOutboxPoisonHandler` / `IRedisOutboxPoisonHandler`).

### Differences at a glance

| Aspect | `Sa.Outbox.PostgreSql` | `Sa.Outbox.Redis` |
|---|---|---|
| Storage | tables `outbox__msg$`, `outbox` (task queue), `outbox__log$`, `outbox__error$`, `outbox__type$`, `outbox__offset$` (names derive from the base name, default `outbox`) | streams `stream:{tenant}:{part}:{type}` + PEL + `tenants` set |
| Claiming | `SELECT … FOR UPDATE SKIP LOCKED` on the task queue with `task_lock_expires_on` | `XAUTOCLAIM` by idle time (`PendingClaimIdle`) |
| Retry clock | `task_lock_expires_on` / `BatchingWindow` | PEL idle time only |
| `Postpone`/`Retry` delay | honored (`lock_expires_on = now + delay`) | **ignored**; retried after `PendingClaimIdle` |
| Provider-level attempt limit | consumer-level only (`MaxDeliveryAttempts` in the courier); a task stuck in `Processing` can be re-rented | `XPENDING` delivery count, capped by `RedisOutboxConsumeSettings.MaxDeliveryAttempts` |
| Status persistence | every status is written to the task queue (`outbox`) / `outbox__log$` | only `XACK` / leave pending / poison |
| Poison policy | de-duplicated `__error$` + optional `IPgOutboxPoisonHandler` (`Default` keeps `__error$`, `Handled` skips it) | `IRedisOutboxPoisonHandler` (default drops with `XACK`); no DLQ |
| Retention | partition-based cleanup and migration (`CleanupSettings`) | inline `XTRIM MINID` with a safe floor, off by default |
| PublishBatchAsync transaction | can join the caller's `PgTransaction` | no publish context (`NotSupportedException`) |
| Schema/migration | migrations run as background jobs | none; keys appear on first publish |
| Delivery log | `outbox__log$` | none; the stream entry remains until retention trims it |
| Group start | `__offset$` per `(group, tenant)` | group cursor (`RedisOutboxConsumeSettings.StartFrom` only when created) |
| Cluster / HA | PostgreSQL replication/HA | single-key commands, safe on Redis Cluster |
| Best fit | transactional consistency and audit | high-throughput append-only log, simple operations |

> The providers are intentionally **not** interchangeable at the storage level: switching packages
> does not migrate pending messages. Drain the old provider before switching.

### In-memory provider (`Sa.Outbox.InMemory`)

A reference implementation of the plug point and a development/test substitute: messages live in a
process-local dictionary, so there is no infrastructure to run and no configuration to bind. Register
it with `AddSaOutboxUsingInMemory(...)`.

The provider has its own readme — behaviour, cancellation and retry semantics, and the limitations
that keep it out of production: [`InMemory/Readme.md`](InMemory/Readme.md).

> The in-memory provider is **not** a production provider. It exists so the pipeline can be exercised
> without a database and so a provider author has a few-hundred-line example instead of a
> several-thousand-line one.

## Dependencies

- **Sa.Schedule** — background job scheduler
- Reference classes from **Sa** (LockRenewer, MurmurHash3, Retry, extensions)
