# Delivery guarantees and acknowledgements

[← Sa.Outbox.PostgreSql](Readme.md) · [Русский](Delivery-ru.md)

## What it actually looks like

By its runtime model this is closer to **Redis Stream** and **Kafka** than to the classic "outbox → broker":

| | Redis Stream | Kafka | here |
|---|---|---|---|
| Log | `XADD` into a stream | append-only partition | `__msg$` + `msg_seq` (BIGSERIAL) |
| Groups | `XGROUP` / `XREADGROUP` | consumer group | `consumer_group` in the group settings |
| Cursor | last-delivered-id per group | `__consumer_offsets` | `__offset$.group_offset_seq` per `(group, tenant)` |
| Partitioning | — | partition | `(tenant, part)` → daily leaves |
| Delivery | PEL + `XACK`, claim by timeout | poll + commit offset | `task_lock_expires_on` + `msg.Ok()/Warn()/…` |
| Ordering | within a stream | within a partition | within `(tenant, part)` |
| Retention | `XTRIM` / `MAXLEN` | time or size | `DROP PARTITION` per day |

What it is *not*: the classic "put it in the outbox, a separate relay publishes it to Kafka/RabbitMQ"
pipeline. There is no broker, no CDC/Debezium and no relay process — the PostgreSQL tables themselves
are the log and the queue, and the consumer reads straight from the database. If you need a bus, this
schema can play that role: consumer groups give the same fan-out.

What a real broker has and this does not:

- no wire protocol or client libraries — the "broker" is a PostgreSQL schema;
- no dynamic rebalancing: groups are static (registered in DI), and parallelism inside a group comes
  from `SKIP LOCKED`, not from partition assignment;
- no global ordering: it exists only within `(tenant, part)`;
- no retention by offset: retention drops whole daily partitions;
- as a bus it works only inside one database — it is shared schema, not network transport.

## Message Lifecycle

How a message travels from `PublishBatchAsync(...)` to `Ok()` — materialization, renting, statuses and
consumer groups — in a separate document: [Lifecycle/Readme.md](Lifecycle/Readme.md).

## Result Statuses

After processing each message, call exactly one method:

| Method | When to use | Next action |
|---|---|---|
| `msg.Ok()` | Everything went fine | Status written, row is not rented again (removed with its partition) |
| `msg.Created()` | Side-effect resource created | Status written, row is not rented again |
| `msg.Accepted()` | Accepted for async processing | Status written, row is not rented again |
| `msg.NoContent()` | Processed, no data to return | Status written, row is not rented again |
| `msg.Fail(ex)` | Unrecoverable failure | Logged to `__error$`, no retry |
| `msg.Warn(ex)` | Transient issue (network, timeout) | Rented again after the batching window |
| `msg.Postpone(ts)` | Need to wait before retry | Requeued after `ts` |
| `msg.Retry(ts, reason)` | Retry with metadata | Requeued with attempt info |
| `msg.Aborted(reason)` | Intentionally skip | Marked skipped, no retry |
| `msg.ErrorMaxAttempts()` | Max attempts exhausted | Logged to `__error$`, no retry |

`Error`/`Error5xx` and `ErrorMaxAttempts` are additionally handed to `IPgOutboxPoisonHandler` before
the status is written; see [Poison Handler](Setup/Payloads.md#poison-handler-permanent-failures).
