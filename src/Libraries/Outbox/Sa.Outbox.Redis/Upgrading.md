# Upgrade existing consumers

[← Sa.Outbox.Redis](Readme.md) · [Русский](Upgrading-ru.md)

## Migrating to 0.23

When a parent span is available, stream entries include optional fields `s` (SpanId)
and `f` (trace flags). Older entries need no migration.

Use `IOutboxMessagePublisher.PublishAsync` for one message and `PublishBatchAsync` for a collection.
Both accept `OutboxPublishOptions` and return `ValueTask<ulong>` with the accepted count.
Acceptance inside a caller-owned transaction still requires commit. Tenant grouping is available
through extension methods.

```csharp
await publisher.PublishAsync(message, tenantId: 1, cancellationToken: ct);
await publisher.PublishBatchAsync(messages, tenantId: 1,
    options: new(TraceId: traceId), cancellationToken: ct);
```

`PublishSingle`, `Publish`, `PublishSingleWithTrace` and `IOutboxMessagePublisherWithTrace`
have been removed. Replace `AddMetadataWithTraceId` with `AddMetadata` and its optional `getTraceId`.
PostgreSQL transactions use `PgOutboxPublishOptions.InTransaction(tx, traceId)`.
Redis rejects a non-null `Context` before writing.

Trace resolution follows call options, metadata, the active W3C Activity, then a generated UUID v7.
`Guid.Empty` means no override. ASP.NET Core activities flow automatically, including when Outbox
telemetry is disabled. A trace id can correlate multiple messages. An explicit message trace id
does not change the HTTP request Activity.

## Migrating 0.1 → 0.2

- **Nothing in Redis is migrated.** The default key (`AddSaOutboxUsingRedis(cfg)`) keeps the previous
  `sa:outbox` prefix; streams, groups and the PEL are read as before.
- **A non-default provider key** gets a `:{key}` suffix (`sa:outbox:billing:...`), so providers on
  one database never share streams. The suffix is applied after `WithOutboxSettings` and
  `WithConfiguration`; to pin an exact prefix, add an `Options` action, which runs last:
  `Options(o => o.Configure(s => s.KeySettings.Prefix = "sa:outbox"))`.
- **Registration**: the one-call `AddSaOutboxUsingRedis(cfg, outbox, key)` overload; settings and
  commands are keyed, and the default key keeps its unkeyed aliases (`IDatabase`,
  `RedisOutboxSettings`, the publisher).
- **0.18 contracts**: `IOutboxBulkWriter` has one batch method, `OutboxDeliveryMessage<T>` is a flat
  record with a `RentToken` (see [`Sa.Outbox/PlugServices/Readme.md`](../Sa.Outbox/PlugServices/Readme.md)).
