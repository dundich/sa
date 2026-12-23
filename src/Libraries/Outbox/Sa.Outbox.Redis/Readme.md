# Sa.Outbox.Redis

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


**English** | [Русский](Readme-ru.md)

A minimal Redis Streams implementation of the Outbox provider for `Sa.Outbox`. Same publish and
delivery contract as `Sa.Outbox.PostgreSql`, but the log, the consumer cursors and the retry state
live in Redis. There is no provider-side bookkeeping outside the stream: an entry that is not
acknowledged stays in the consumer group's pending entries list (PEL), and that list — together with
Redis's delivery counter — is the retry state.

No Lua: every operation is one or a few ordinary Redis commands, pipelined where they do not depend
on each other. Every command touches a single key, so the provider works on a Redis Cluster as is.

## Installation

```bash
dotnet add package Sa.Outbox.Redis
```

## Contents

- [Installation](#installation)
- [Keys](#keys)
- [Quick start](#quick-start)
- [Connection](#connection)
- [Turning the provider off](#turning-the-provider-off)
- [Registering the same key twice](#registering-the-same-key-twice)
- [PublishBatchAsync: the algorithm](#publish-the-algorithm)
- [Delivery: the algorithm](#delivery-the-algorithm)
  - [Rent: one poll](#rent-one-poll)
  - [Finish: appending the outcome](#finish-appending-the-outcome)
  - [Extend: keeping a batch alive](#extend-keeping-a-batch-alive)
- [Settings](Configuration/Readme.md)
  - [Retention](Configuration/Readme.md#retention)
  - [Poison messages](Configuration/Readme.md#poison-messages)
- [Several providers in one container](#several-providers-in-one-container)
- [Migrating 0.1 → 0.2](#migrating-01--02)
- [Limitations](#limitations)

## Keys

| Key | Type | Purpose |
|---|---|---|
| `sa:outbox:stream:{tenant}:{part}:{type}` | stream | the message log of one (tenant, part, payload type) |
| `sa:outbox:tenants` | set | tenant ids that have ever published |

The consumer group itself is not a key: it lives inside the stream, and its name is the consumer
group id passed to `AddDelivery`/`AddDeliveryScoped`. Adding a group costs nothing — it reads the
same log with its own cursor.

## Quick start

```csharp
using Sa.Outbox;
using Sa.Outbox.Delivery;
using Sa.Outbox.Publication;
using Sa.Outbox.Redis;

IHost host = Host.CreateDefaultBuilder()
    .ConfigureServices(services => services
        .AddSaOutbox(builder => builder
            .WithTenants((_, tenants) => tenants.WithTenantIds(1, 2))
            .WithDeliveries(deliveries => deliveries
                .AddDeliveryScoped<OrderConsumer, OrderCreated>((_, group) => group
                    .WithInterval(TimeSpan.FromSeconds(5))
                    .StartImmediately()
                    .WithMaxBatchSize(16)
                    .WithLockDuration(TimeSpan.FromSeconds(10)))))
        .AddSaOutboxUsingRedis(cfg => cfg
            .WithConnectionString("localhost:6379")))
    .Build();

var publisher = host.Services.GetRequiredService<IOutboxMessagePublisher>();
await publisher.PublishBatchAsync([new OrderCreated("order-42")], tenantId: 1);

await host.RunAsync();
```

## Connection

Resolved lazily, on the first command, in this order:

1. `WithDatabase(IDatabase)` / `WithDatabase(Func<IServiceProvider, IDatabase>)`
2. `WithConnectionMultiplexer(IConnectionMultiplexer)` / its factory overload
3. an `IDatabase` the application registered in the container (before
   `AddSaOutboxUsingRedis`); the default provider's own unkeyed alias does not count, so a keyed
   provider never borrows it
4. an `IConnectionMultiplexer` already registered in the container
5. a connection string: `WithConnectionString("…")`, or the `ConnectionStrings:Redis` entry

Only the connection-string path creates the multiplexer, and only that path disposes it. A
multiplexer or database handed in by the application (or registered in DI) belongs to the caller and
is never disposed by the Outbox, so it can be shared with caching, SignalR, etc.

## Turning the provider off

`WithEnabled(false)` is a **registration** switch, not a runtime flag:

```csharp
services.AddSaOutboxUsingRedis(cfg => cfg
    .WithEnabled(configuration.GetValue("Outbox:Redis:Enabled", true))
    .WithConnectionString("localhost:6379"));
```

The call still runs the configuration callback, but nothing is applied to the container: no settings,
no connection (multiplexer, database or factory), no serializer or poison override, no consumer groups
and no `Sa.Schedule` jobs. `Enabled` is `true` by default; a disabled provider leaves no trace in DI,
so the registration can stay in code for every environment and be switched off by configuration.
Providers registered under other keys are unaffected. In the split form (`AddSaOutbox` + this call)
the core still registers the consumer groups, so a disabled provider makes the startup scope-key
check fail and names those groups — skip `AddSaOutbox` too, or use the one-call form.

## Registering the same key twice

A repeated `AddSaOutboxUsingRedis(..., scopeKey)` for one key is tolerated: the provider contracts,
the startup validator, the layout guard, the consumer-group registrations and the schedule
deduplicate. The outbox-settings callbacks of the last registration replace the ones recorded before,
so they run once — not once per registration. The **first** connection registration owns the
`IDatabase`, so register the connection once.

## PublishBatchAsync: the algorithm

```
PublishBatchAsync<TMessage>(messages, tenantId)
  1. metadata: part name (AddMetadata<TMessage>) + PayloadId + CreatedAt = TimeProvider.GetUtcNow()
  2. stream key = sa:outbox:stream:{tenantId}:{part}:{typeof(TMessage).Name}
  3. XADD each message (one pipelined IBatch, not MULTI/EXEC)
       i = PayloadId, t = typeof(TMessage).FullName, c = CreatedAt ms, p = serialized payload
  4. SADD sa:outbox:tenants {tenantId}
  5. retention trim (if enabled): throttled per stream, see Retention
```

1. `IOutboxMessagePublisher` takes part and payload id from the metadata registered with
   `AddMetadata<TMessage>`; `CreatedAt` comes from the ambient `TimeProvider`.
2. The stream is the unit of ordering: one stream per `(tenant, part, payload type)`. Type identity
   is the **simple** name (`typeof(T).Name`, matching `OutboxMessageFilter.PayloadType`). Two types
   from different namespaces sharing one simple name share a stream — give them different names or
   different parts.
3. Every message of the batch is an independent `XADD`, pipelined through `IBatch`. There is no
   transaction: each append is atomic on its own.
4. The tenant is added to the `tenants` set read by `IOutboxTenantDetector`.
5. If retention is enabled, the stream is trimmed right after the batch, subject to the per-stream
   `TrimInterval` throttle. The trim never touches pending or undelivered entries.

A publish context is **not** supported: `InsertBulk(..., context)` throws
`NotSupportedException` instead of silently dropping a caller's transaction. `PublishBatchAsync` returns the
number of appended entries.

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
                  ├─ IConsumer<TMessage>.Consume(...)  → context.Ok()/Warn()/Retry()/Error()…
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
   PEL under the call's `TransactId`.
5. While the consumer works, `LockRenewer` calls `ExtendDelivery` every `LockRenewal`, resetting the
   idle clock so a long batch is not stolen.
6. `ReturnDelivery` applies the outcome: `XACK` on success, nothing on retryable results (the entry
   stays pending), poison handler + `XACK` on permanent failure.

### Rent: one poll

1. `XGROUP CREATE … MKSTREAM` on first use (a `BUSYGROUP` reply is fine), at the position selected
   by `ConsumeSettings.StartFrom` (`Lookback` = `FromDate`, `Beginning` = `0-0`, `Now` = `$`). The
   start position only matters when the group is created; changing it later does not move it.
2. `XAUTOCLAIM <group> <consumer> <PendingClaimIdle> <cursor>` walks the PEL page by page and claims
   entries idle for at least `PendingClaimIdle` (10 minutes by default). The `NextStartId` of the
   result is passed to the next call, so one poll scans the whole PEL without revisiting entries.
   The consumer name is the call's `TransactId`.
3. `XPENDING` reads the delivery counter of the claimed ids. An entry whose counter exceeds
   `ConsumeSettings.MaxDeliveryAttempts` is handed to `IRedisOutboxPoisonHandler` and acknowledged
   instead of being delivered again — this is the poison-message guard.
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

### Finish: appending the outcome

- success (`Ok`, `Created`, `301`, …) → `XACK`;
- `Postpone`/`Retry`/`Warn`/`Pending` → no command at all: the entry stays pending and is claimed
  again after `PendingClaimIdle`;
- `Error`/`Error5xx`/`MaximumAttemptsError` → poison handler, then `XACK`.

`Postpone`/`Retry` do not carry a due date here: the stream-only model has no per-entry timer, so the
retry granularity is `PendingClaimIdle`.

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

## Settings

Settings layers, keys, retention and poison-message handling — in a separate document:
[Configuration/Readme.md](Configuration/Readme.md).

## Several providers in one container

`AddSaOutboxUsingRedis` takes a provider key (also the `scopeKey`), so one container can host several
Redis outboxes — each with its own connection, settings, schedule and consumer groups:

```csharp
services
    .AddSaOutboxUsingRedis(
        "cache",                                     // provider key
        r => r.WithConnectionString("cache"),
        outbox => outbox.WithDeliveries(d => d.AddDelivery<CacheConsumer, CacheEvent>("cache_events")))
    .AddSaOutboxUsingRedis(
        "billing",
        r => r.WithConnectionString("billing"),
        outbox => outbox.WithDeliveries(d => d.AddDelivery<InvoiceConsumer, Invoice>("invoices")));

var cache = sp.GetRequiredService<IOutboxPublisherResolver>().GetPublisher("cache");
```

- Settings, named options, `IDatabase` and every command are per provider; `WithOutboxSettings` /
  `WithConfiguration` apply to their own key only. `WithMessageSerializer` is keyed too: it affects
  this provider only, and a provider without one follows the container-level serializer (the core
  JSON serializer is the last fallback).
- A provider registered under a non-default key without its own prefix automatically gets a
  `:{providerKey}` suffix (`sa:outbox:cache:...`), so two providers on one Redis database never
  collide.
- Without a key (`AddSaOutboxUsingRedis(cfg)`) everything behaves as before: default key `outbox`,
  prefix `sa:outbox`, unkeyed aliases for `IDatabase`/settings/publisher.
- The startup `RedisMultiProviderGuard` fails when two providers point at the same endpoint and
  database with the same prefix (every message would be delivered twice); an explicit
  `IDatabase`/`IConnectionMultiplexer` factory is not checked — its endpoint is unknown until it runs.
- Tenants are shared per container, and consumer group ids may repeat (composite keys).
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
