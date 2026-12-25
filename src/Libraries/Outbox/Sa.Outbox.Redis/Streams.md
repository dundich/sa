# Stream keys, publishing and limitations

[← Sa.Outbox.Redis](Readme.md) · [Русский](Streams-ru.md)

## Keys

| Key | Type | Purpose |
|---|---|---|
| `sa:outbox:stream:{tenant}:{part}:{type}` | stream | the message log of one (tenant, part, payload type) |
| `sa:outbox:tenants` | set | tenant ids registered for publication |

The consumer group itself is not a key: it lives inside the stream, and its name is the consumer
group id passed to `AddBatchConsumerSingleton`/`AddBatchConsumer`. Adding a group costs nothing — it reads the
same log with its own cursor.

## PublishBatchAsync: the algorithm

```
PublishBatchAsync<TMessage>(messages, tenantId)
  1. metadata: part name (AddMetadata<TMessage>) + PayloadId + CreatedAt = TimeProvider.GetUtcNow()
  2. stream key = sa:outbox:stream:{tenantId}:{part}:{typeof(TMessage).Name}
  3. SADD sa:outbox:tenants {tenantId}
  4. XADD each message (one pipelined IBatch, not MULTI/EXEC)
       i = PayloadId, t = typeof(TMessage).FullName, c = CreatedAt ms, p = serialized payload
  5. retention trim (if enabled): throttled per stream, see Retention
```

1. `IOutboxMessagePublisher` takes part and payload id from the metadata registered with
   `AddMetadata<TMessage>`; `CreatedAt` comes from the ambient `TimeProvider`.
2. The stream is the unit of ordering: one stream per `(tenant, part, payload type)`. Type identity
   is the **simple** name (`typeof(T).Name`, matching `OutboxMessageFilter.PayloadType`). Two types
   from different namespaces sharing one simple name share a stream — give them different names or
   different parts.
3. After serialization the provider registers the tenant in the `tenants` set read by
   `IOutboxTenantDetector`. A registration failure prevents dispatch.
4. Each message has its own `XADD` in the pipeline. The tenant remains discoverable on
   partial failure. If all appends fail or cancellation follows registration, the tenant
   may have no messages.
5. If retention is enabled, the stream is trimmed right after the batch, subject to the per-stream
   `TrimInterval` throttle. The trim never touches pending or undelivered entries.

Cancellation before dispatch stops the batch. After dispatch, the provider awaits all
`XADD` results. Cancelling retention leaves the published count intact.

A publish context is **not** supported: `InsertBulk(..., context)` throws
`NotSupportedException` instead of silently dropping a caller's transaction. `PublishBatchAsync` returns the
number of appended entries.

## Limitations

- Retention is inline and per stream; a stream that stops receiving publishes is not trimmed (it is
  also not growing). Trimming never removes entries a group still needs, but it is not a substitute
  for `maxmemory` as a hard upper bound.

- No publish context/transaction; see above.
- Retry timing is coarse: a failed or postponed message is redelivered after `PendingClaimIdle`, not
  after the delay passed to `Postpone`/`Retry`. Every claim also counts toward the provider's
  `MaxDeliveryAttempts`, postponements included.
- Delivery is at-least-once: an entry idle longer than `PendingClaimIdle` while a batch is still
  running is re-delivered. Consumers must be idempotent.
- Ordering is per stream — per `(tenant, part, payload type)`, not global.
