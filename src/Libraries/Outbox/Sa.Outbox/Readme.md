# Sa.Outbox

Native AOT applications must register a source-generated serializer through `WithMessageSerializer`.
The reflection-based default is registered only when dynamic code is supported.

## Migrating to 0.23

When publishing from ASP.NET Core, Outbox automatically inherits the current W3C Activity's TraceId.
If the resolved TraceId matches, the provider stores the SpanId and flags of the publish Activity
or the ambient Activity.
With `WithMaxBatchSize(1)`, Outbox automatically opens an Activity around `ConsumeAsync`.
If the consumer already calls `StartConsume`, remove that call or set
`AutoStartConsumerSpan = false` to avoid duplicate spans.
Batch consumers call `using var span = telemetry.StartConsume(message);` inside their loop.
To propagate TraceId to `HttpClient` and subsequent `PublishAsync` calls without a listener,
use `services.AddOutboxTelemetry(o => o.PropagateWithoutListener = true);`.
Legacy records and mismatched TraceIds use a placeholder parent in the message's
trace. Outbox does not propagate `tracestate` or baggage.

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

Base infrastructure library for implementing the **Transactional Outbox** pattern in distributed .NET systems. Guarantees atomic message recording alongside business operations within a single database transaction, with reliable delivery, retries, locking, multi-threading, and multi-tenancy support.

Defines abstractions and core logic — concrete database work is implemented by provider packages (`Sa.Outbox.PostgreSql`, `Sa.Outbox.Redis`).

---

## Contents

- [Quick Start](#quick-start)
  - [1. Install a provider package](#1-install-a-provider-package)
  - [2. Configure DI](#2-configure-di)
- [Architecture](#architecture)
  - [Two lifecycle stages](#two-lifecycle-stages)
- [Delivery Status Codes](#delivery-status-codes)
- [Metrics](#metrics)
- [Configuration](Configuration/Readme.md)
  - [Consumer Registration](Configuration/Readme.md#consumer-registration)
  - [Runtime Settings Management](Configuration/Readme.md#runtime-settings-management)
  - [Consumption Settings](Configuration/Readme.md#consumption-settings)
  - [Empty-Queue Wait Policy](Configuration/Readme.md#empty-queue-wait-policy)
  - [Global DI Overrides](Configuration/Readme.md#global-di-overrides)
  - [PublishBatchAsync Settings](Configuration/Readme.md#publish-settings)
  - [Serialization](Configuration/Readme.md#serialization)
  - [Multi-Tenancy](Configuration/Readme.md#multi-tenancy)
  - [Message Metadata](Configuration/Readme.md#message-metadata)
- [Available Providers](#available-providers)
  - [What both providers share](#what-both-providers-share)
  - [Differences at a glance](#differences-at-a-glance)
- [Provider Requirements](#provider-requirements)
  - [Registration and startup validation](#registration-and-startup-validation)
  - [Keeping the payload after the call](#keeping-the-payload-after-the-call)
- [Dependencies](#dependencies)
- [License](#license)

## Quick Start

### 1. Install a provider package

```bash
dotnet add package Sa.Outbox.PostgreSql
```

### 2. Configure DI

```csharp
builder.Services
    .AddSaOutbox(builder => builder
        .WithTenants((_, ts) => ts.WithTenantIds(1, 2, 3))
        .WithDeliveries(b => b.AddDelivery<MyConsumer, MyMessage>())
    )
    // Provider registration (example — PostgreSQL)
    .AddSaOutboxUsingPostgreSql(cfg => cfg
        .WithDataSource(ds => ds.Options(ob => ob.Configure(o => o.ConnectionString = "Host=localhost;Database=outbox")))
    );
```

---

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

---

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

---

## Metrics

The outbox records OpenTelemetry-compatible metrics on a `System.Diagnostics.Metrics.Meter` named
`{ApplicationName}.Sa.Outbox` (`OutboxTelemetryNames.MeterName`). Register that name with your meter
provider or nothing is recorded:

```csharp
builder.Services.AddOpenTelemetry().WithMetrics(metrics => metrics
    .AddMeter("Billing.Api.Sa.Outbox")   // or AddMeter(telemetry.Names.MeterName)
    .AddOtlpExporter());
```

| Instrument | Type | Unit | Attributes | Meaning |
|---|---|---|---|---|
| `outbox.publish.messages` | Counter | `{message}` | `outbox.provider`, `outbox.part` | Messages the provider reported as inserted, per chunk |
| `outbox.deliver.messages` | Counter | `{message}` | `outbox.provider`, `outbox.consumer_group`, `outbox.outcome` | Messages finished by the delivery pipeline, by final status (fully confirmed batches only) |
| `outbox.deliver.unconfirmed` | Counter | `{message}` | `outbox.provider`, `outbox.consumer_group` | Messages left unconfirmed when returning a batch |
| `outbox.deliver.duration` | Histogram | `s` | `outbox.provider`, `outbox.consumer_group` | Time one non-empty pass spends from the rent call to its persisted statuses |
| `outbox.backlog.messages` | ObservableGauge | `{message}` | `outbox.provider`, `outbox.consumer_group` | Tasks the delivery loop would rent on its next poll |
| `outbox.delivery.age` | ObservableGauge | `s` | `outbox.provider`, `outbox.consumer_group` | Age of the oldest rentable task, from the message's creation |

`outbox.outcome` is a bounded set — `ok` (`Ok`..298), `aborted` (299, a consumer that deliberately
gave up on the message), `postponed` (103), `retry` (`Retry` and 4xx), `dead` (5xx, including
`MaximumAttemptsError`), `skipped` (`MovedPermanently`/301 and anything outside those ranges) — so a
consumer's error text never becomes a tag. Tenant, message and trace ids stay in traces and logs; they
are not metric attributes.

`outbox.provider` on a metric is the outbox **provider key** — the scope key the provider was
registered under, `outbox` by default — because that is what tells two providers of the same kind
apart. The `outbox.store` span uses the same attribute name for the provider **name** from its
descriptor (`PostgreSql`); the two differ on purpose, since the name cannot distinguish two PostgreSQL
providers.

The two gauges exist only for providers that register `IOutboxBacklogProbe` (PostgreSQL does). A
provider without one publishes no series at all, so "cannot tell" never looks like an empty queue. The
sample is refreshed at most once every 30 seconds, and the first scrape after startup can still be
empty — the callback must be synchronous, so the refresh runs in the background.

Baseline alerts: `outbox.delivery.age` above your SLA for five minutes, any `dead` increment, a
sustained retry ratio (for example retry over 20% for ten minutes), a backlog that grows monotonically
for fifteen minutes, and `outbox.publish.messages` at zero while the application is handling traffic.

## Configuration

Consumer registration, consumption and publication settings, serialization, multi-tenancy and
runtime management — in a separate document: [Configuration/Readme.md](Configuration/Readme.md).

## Available Providers

| Provider | Package | Status |
|----------|---------|--------|
| PostgreSQL | [`Sa.Outbox.PostgreSql`](../Sa.Outbox.PostgreSql) | ✅ production-ready |
| Redis | [`Sa.Outbox.Redis`](../Sa.Outbox.Redis) | 🔧 in development |
| In-memory | built into `Sa.Outbox` | 🧪 reference / dev-test only |

The core is provider-agnostic: the same `AddSaOutbox`, tenant/metadata registrations and consumer
declarations work on top of either package. Only storage and delivery mechanics differ.

### What both providers share

- The same contract: `IOutboxMessagePublisher`, `IConsumer<TMessage>`, `OutboxConsumerSettings`,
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
- One id generator: `Sa.Outbox.IdGen.IOutboxIdGenerator` (UUID v7 by default; 0.22 moved it here from
  `Sa.Outbox.PostgreSql.IdGen`) is registered by the core and used twice — the publisher calls it to
  stamp a trace id when the caller supplies `Guid.Empty`, and a provider calls it for its
  storage-side message identity (PostgreSQL's `msg_id`). Two separate calls, so the two values
  differ; register your own generator anywhere in the container (the default is added only when none
  is registered, and a later registration still wins) to change both, but keep it unique and
  time-ordered.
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

---

## Provider Requirements

A provider must implement three key interfaces:

| Interface | Purpose |
|-----------|---------|
| `IOutboxBulkWriter` | Bulk message insertion into DB |
| `IOutboxDeliveryManager` | Locking and message dispatch |
| `IOutboxTenantDetector` | Tenant ID source (optional; `ITenantSource` is the base contract) |

### Registration and startup validation

A provider package registers the three contracts through one call, which also declares its identity
and capabilities and validates the installation at startup:

```csharp
services.AddOutboxProvider(
    new OutboxProviderDescriptor(
        "PostgreSql",
        OutboxProviderCapabilities.PublishContext
        | OutboxProviderCapabilities.TenantDetection
        | OutboxProviderCapabilities.LockExtension
        | OutboxProviderCapabilities.Postponement),
    provider => provider
        .WithBulkWriter<OutboxBulkWriter>()
        .WithDeliveryManager<OutboxDeliveryManager>()
        .WithTenantDetector<OutboxTenantDetector>());
```

`AddOutboxProvider` rejects a second provider with a different name and a provider without a bulk
writer; constructing `IOutboxProviderRegistry` rejects a missing delivery manager when consumer groups
exist and a missing detector when the `TenantDetection` capability is declared. The provider is logged
once at startup. See [`PlugServices/Readme.md`](PlugServices/Readme.md) for the full contract.

> **Consumer ownership.** The `messages` memory passed to `IConsumer.Consume` and every context
> in it are owned by the pipeline for the duration of that call. The contexts are recycled once
> the statuses are persisted, so a consumer must not retain them (or the payload reached through
> them) beyond the returned task. `OutboxPartInfo`, `OutboxTaskDeliveryInfo`, `OutboxRentToken`
> and `OutboxDeliveryMessage<T>` are `readonly record struct`s.
>
> **Provider shape (0.18).** `IOutboxBulkWriter` has exactly one abstract method — the batch shape,
> with one shared part and no per-message wrapper; the per-message overloads were removed.
> `OutboxDeliveryMessage<T>` is a flat record (`PayloadId`, `Payload`, `PartInfo`, `DeliveryInfo`,
> `TraceId`) with an explicit `RentToken` the provider reads back from `IOutboxContext.RentToken`. See
> [`PlugServices/Readme.md`](PlugServices/Readme.md) for the details and the migration.

### Keeping the payload after the call

Take the payload object itself, not the context:

```csharp
public async ValueTask Consume(
    OutboxConsumerSettings settings,
    OutboxMessageFilter filter,
    ReadOnlyMemory<IOutboxContextOperations<OrderCreated>> messages,
    CancellationToken ct)
{
    var owned = new List<OrderCreated>(messages.Length);

    foreach (IOutboxContextOperations<OrderCreated> message in messages.Span)
    {
        // The reference (or the value, for a struct) belongs to you from here on.
        owned.Add(message.Payload);
        message.Ok();
    }

    // The contexts are recycled when Consume returns; `owned` is not.
    await _inbox.SaveAsync(owned, ct);
}
```

If `TMessage` is mutable, or a custom `IOutboxMessageSerializer` can return pooled/reused
buffers, clone the data inside `Consume` instead of keeping the reference:

```csharp
byte[] owned = JsonSerializer.SerializeToUtf8Bytes(message.Payload);
```

Do not keep the `IOutboxContextOperations<T>` instance (or a `messages` slice) in a field,
static collection, background task, or log scope.

---

## Dependencies

- **Sa.Schedule** — background job scheduler
- Reference classes from **Sa** (LockRenewer, MurmurHash3, Retry, extensions)

---

## License

MIT
