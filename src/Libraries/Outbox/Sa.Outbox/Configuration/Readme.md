# Configuration

**English** | [Русский](Readme-ru.md)

Consumer registration, consumption and publication settings, serialization, multi-tenancy and runtime management for the `Sa.Outbox` core. Part of the [`Sa.Outbox`](../Readme.md) documentation; storage and delivery are the provider's job — see [Available providers](../Readme.md#available-providers).

## Contents

- [Consumer Registration](#consumer-registration)
- [Runtime Settings Management](#runtime-settings-management)
- [Consumption Settings](#consumption-settings)
- [Empty-Queue Wait Policy](#empty-queue-wait-policy)
- [Global DI Overrides](#global-di-overrides)
- [PublishBatchAsync Settings](#publish-settings)
- [Serialization](#serialization)
- [Multi-Tenancy](#multi-tenancy)
- [Message Metadata](#message-metadata)

## Consumer Registration

```csharp
builder.Services.AddSaOutbox(builder => builder
    .WithDeliveries(d => d
        // Singleton delivery (one instance for the whole app)
        .AddDelivery<MyConsumer, MyMessage>("orders", (sp, cs) => {
            cs
                .WithMaxBatchSize(32)
                .WithLockDuration(TimeSpan.FromSeconds(10))
                .WithMaxDeliveryAttempts(5)
                .WithInterval(TimeSpan.FromSeconds(30))
                .WithInitialDelay(TimeSpan.FromSeconds(5));
        })
        // Scoped delivery (DI-scoped per delivery)
        .AddDeliveryScoped<TenantAwareConsumer, EventData>("events")
    )
);
```

> **Self-bootstrapping:** `DeliveryJob` automatically registers settings into `IOutboxConsumerManager` on first execution. No separate bootstrap service needed — each job reads live snapshots from the manager, including runtime changes via `Apply()`.

A group's settings can also come from `IConfiguration` instead of code: `AddDelivery` /
`AddDeliveryScoped` take an optional `configurationKey`, and the core applies the
`Outbox:DeliveryGroups:{group}` section by convention — the prefix is changed (or disabled) with
`WithDeliveryConfigurationSection(...)`:

```csharp
builder.Services.AddSaOutbox(builder => builder
    .WithDeliveryConfigurationSection("Outbox:DeliveryGroups") // default; null disables the convention
    .WithDeliveries(d => d.AddDeliveryScoped<OrderConsumer, OrderPlaced>("orders"))
);
```

The convention is implemented by the core, the section itself is bound by the provider package —
see [`Configuration/Readme.md`](../../Sa.Outbox.PostgreSql/Configuration/Readme.md#pgoutboxdeliveryoptions)
for the PostgreSQL binding rules (nullable properties, precedence, what is deliberately excluded).

## Runtime Settings Management

`IOutboxConsumerManager` allows changing settings without restarting:

```csharp
// Atomic swap — new snapshot applied atomically
manager.Apply("orders", s => s with { MaxBatchSize = 64 });

// Pause / Resume
manager.Pause("orders");
manager.Unpause("orders");

// Subscribe to changes
using var sub = manager.Subscribe("orders", updated =>
{
    // react to settings change
});

// Check state
bool paused = manager.IsPaused("orders");
bool registered = manager.IsRegistered("orders");

// Unregister (removes settings AND detaches external control)
manager.Unregister("orders");

// List all registered groups
var allGroups = manager.GetAllConsumerGroupIds();
```

Every member also has an `OutboxGroupKey(providerKey, groupId)` overload: with several providers the
same group id may exist under different keys, so the string overloads target the default provider and
throw an ambiguity error when the id is not unique. String keys and their overloads are preserved for
single-provider applications.

## Consumption Settings

`OutboxConsumerSettings` is a single immutable record. All parameters are set through `OutboxConsumerSettingsBuilder`:

> **Migration note (0.22 → next):** the job-level retry-on-error setting was removed with `Sa.Schedule`'s `IfErrorRetry`. `RetryCountOnError` (on `OutboxConsumerSettings`, `OutboxDefaults` and `PgOutboxDeliveryOptions`), `WithRetryCountOnError`, `WithNoRetries` and `WithInfiniteRetries` no longer exist. The old configuration key is ignored; a delivery job's unhandled failure now closes the application on the first failure. Message-level retries (`MaxDeliveryAttempts`, courier backoff, `Retry`/`Warn`) are unaffected.

| Parameter | Default | Description |
|-----------|---------|-------------|
| `ConsumerGroupId` | — | Unique group identifier |
| `AsSingleton` | true | Singleton (one per cluster) vs Scoped |
| `Interval` | 1 min | Execution period between iterations |
| `InitialDelay` | 10 sec | Delay before first execution |
| `ConcurrencyLimit` | 1 | Number of parallel workers |
| `MaxConcurrency` | 48 | Absolute ceiling of processors |
| `IterationDelay` | 0 sec | Delay between iterations within a cycle |
| `MaxProcessingIterations` | 10 | Iterations per cycle (-1 = unlimited) |
| `LockDuration` | 10 sec | Record lock TTL |
| `LockRenewal` | 3 sec | Lock renewal interval |
| `LookbackInterval` | 7 days | History search window for unprocessed messages |
| `MaxDeliveryAttempts` | 3 | Max delivery attempts before DLQ |
| `MaxBatchSize` | 128 | Max messages per batch |
| `BatchingWindow` | 3 sec | Message aggregation window |
| `PerTenantTimeout` | 0 | Timeout per tenant processing |
| `PerTenantMaxDegreeOfParallelism` | 1 | Tenant parallelism (1 = sequential, -1 = all cores) |
| `Paused` | false | Pause flag |
| `IdleMaxInterval` | 0 (disabled) | Upper bound of the adaptive empty-queue poll back-off; must be `>= Interval` when set |

**`ConsumerGroupId` is an identity, not a label.** `AddDelivery` / `AddDeliveryScoped` use it verbatim
as the consumer's DI key, the settings key, the job name and part of the PostgreSQL partition name.
Only lowercase ASCII letters, digits and underscores are accepted; `es-group`, `ES_GROUP` and the
like throw `ArgumentException` instead of being silently rewritten to `es_group`, so two
registrations can never collapse into one group.

The same rule covers a name derived by `IConsumerGroupNamingStrategy` (the `AddDelivery` overloads
without an id): a strategy that returns `Orders-V2` also fails registration instead of becoming
`orders_v2`. The error names the strategy as the source.

## Empty-Queue Wait Policy

Empty-queue back-off is opt-in per consumer group. Set the base `Interval` (used while work flows) and the cap `IdleMaxInterval` (used while empty):

```csharp
builder.Services.AddSaOutbox(builder => builder
    .WithDeliveries(d => d
        .AddDelivery<OrderConsumer, OrderPlaced>("orders", (_, cs) => cs
            .WithInterval(TimeSpan.FromSeconds(5))      // 5 s while work is flowing
            .WithIdleBackoff(TimeSpan.FromMinutes(2))   // grow up to 2 min while empty
        )
        .AddDelivery<AuditConsumer, AuditEvent>("audit", (_, cs) => cs
            .WithInterval(TimeSpan.FromSeconds(1))
            .WithFixedInterval()                        // keep this group responsive
        )
    ));
```

The DI default is `ExponentialIdleWaitStrategy` (x2 per empty poll, 20% jitter); it is inert until a group calls `WithIdleBackoff`. Override the algorithm globally by type or by instance:

```csharp
builder.Services.AddSaOutbox(builder => builder
    .WithDeliveryBatcher<MyBatcher>()                                   // custom batch-size calculator
    .WithIdleWaitStrategy(new ExponentialIdleWaitStrategy(1.5, 0.3))   // custom multiplier / jitter
    // or: .WithIdleWaitStrategy<MyIdleStrategy>()                      // fully custom IEmptyQueueWaitStrategy
);
```

See [`Delivery/Readme.md`](../Delivery/Readme.md) → *Configuring the wait policy* for a custom
`IEmptyQueueWaitStrategy` implementation.

---

## Global DI Overrides

```csharp
builder.Services.AddSaOutbox(builder => builder
    .WithDeliveryBatcher<MyBatcher>()          // custom batch-size calculator
    .WithIdleWaitStrategy<MyIdleStrategy>()    // custom empty-queue wait strategy
);
```

Both are optional: `IDeliveryBatcher` defaults to `DeliveryBatcher` (passthrough of `MaxBatchSize`), and `IEmptyQueueWaitStrategy` defaults to `ExponentialIdleWaitStrategy`. The default idle strategy is inert until a group opts in with `WithIdleBackoff(maxInterval)`, so out-of-the-box behavior is a fixed `Interval` poll.

---

## PublishBatchAsync Settings

`WithPublishSettings` customizes `OutboxPublishSettings` (currently `MaxBatchSize`, default 256) for one outbox
scope:

```csharp
builder.Services.AddSaOutbox(builder => builder
    .WithPublishSettings((_, settings) => settings.WithMaxBatchSize(1024)),
    scopeKey: "billing");
```

The record is immutable, so the delegate receives the current instance and returns the next one. That
is the contract: an `Action<OutboxPublishSettings>` could only mutate a copy nobody used, which made
every call a silent no-op. **Migration:** rewrite an `Action`-shaped call as
`(_, settings) => settings.WithMaxBatchSize(n)`; a statement-body lambda must return the settings.

The delegate is keyed by the outbox scope, so each provider keeps its own publish settings; the
default provider also exposes them unkeyed. Several calls for one scope compose in registration
order — each receives the previous result — while a repeated `AddSaOutbox` for the same scope
replaces the callbacks it recorded before instead of applying them twice.

### Publication failures

A storage failure surfaces as `Sa.Outbox.Exceptions.OutboxPublishException`. It exposes `Sent` (how
many messages were **accepted** before the failing chunk) and `Items` (the payload id and trace id of
each message in that chunk). A retry keeps the same trace id only when the caller supplied it; an id
the outbox generated is reported for correlation and idempotency but cannot be fed back through
`PublishBatchAsync`. `Sent` and `Items` are best effort, not an exact ledger: chunks before the failing one stay
accepted, and a provider that writes before its own bookkeeping — Redis appends the stream entries
before updating the tenant set — may already have stored part of the reported chunk. Retrying is
therefore at-least-once and must be idempotent on the payload id. Publishing inside a caller-supplied
transaction changes what `Sent` means: nothing is committed until that transaction commits, so the
earlier chunks roll back with it. Cancellation, argument errors and an unsupported publish context are
not wrapped and reach the caller unchanged; every other exception, including an unexpected provider
failure, is treated as a storage failure so the failing chunk is never lost. The tenant-grouping
overloads (`PublishBatchAsync(messages, getTenantId)` and the `IOutboxPublishable` one) publish one tenant at a
time, but a failure in a later group still reports everything the earlier groups accepted in `Sent`.

---

## Serialization

`IOutboxMessageSerializer` lives in the core (`Sa.Outbox.Serialization`) and is the **single**
serialization strategy: a provider stores what it writes and reads what it produced, so the
serializer is registered once and applies to publishing and delivery, whichever provider is used.

The core registers `JsonOutboxMessageSerializer` (UTF-8 JSON, reflection-based) as a fallback. A
provider with no serializer of its own uses it; to replace it, register the serializer either at the
core level — one call for every provider — or through a provider's `WithMessageSerializer(...)`:

```csharp
builder.Services
    .AddSaOutbox(builder => builder
        .WithMessageSerializer<MyJsonSerializer>()   // or an instance / a factory
    )
    .AddSaOutboxUsingPostgreSql(cfg => cfg.WithDataSource(...));
```

```csharp
// Override for this PostgreSQL provider only.
builder.Services.AddSaOutboxUsingPostgreSql(cfg => cfg
    .WithMessageSerializer(MyJsonSerializer.Instance));
```

Implement `Sa.Outbox.Serialization.IOutboxMessageSerializer`. Core configuration sets the shared serializer. PostgreSQL overrides it only for the configured provider key, including the default key.

`OutboxPayloadCodec` is the matching byte bridge for providers that store a payload as a
self-contained array (Redis streams): it serializes through a pooled stream and returns an
exact-size array.

For Native AOT, supply a source-generated `JsonSerializerContext`-based serializer (or another
non-reflection format) and deploy the same serializer on the publishing and consuming side before
the first message is written.

---

## Multi-Tenancy

The tenant source is set by choosing **one** of the modes below — they are mutually
exclusive, so pick a single chain per registration.

```csharp
// Mode 1: explicit static list of tenant IDs
.WithTenants((_, ts) => ts.WithTenantIds(1, 2, 3))
```

```csharp
// Mode 2: auto-detect tenants from messages at runtime
.WithTenants((_, ts) => ts.WithAutoDetect())
```

The detector itself is a provider concern: the provider package ships one (PostgreSQL reads the
tenant column of the message table) and a custom implementation is plugged at the provider level —
`AddOutboxProvider(..., p => p.WithTenantDetector<MyDetector>())`, see
[`PlugServices/Readme.md`](../PlugServices/Readme.md). Per-tenant parallelism is a consumer-group
setting, not a tenant-source setting: `WithPerTenantMaxDegreeOfParallelism(3)` (or
`WithTenantMaxParallelism()` for one worker per CPU) on `OutboxConsumerSettingsBuilder`.

> **Note:** `WithTenantIds`, `WithTenantSource`, and `WithTenantProvider` all mark the
> tenant source as authoritative by disabling auto-detection internally
> (equivalent to appending `.WithNoAutoDetect()`). Any of them can be combined with
> the consumer-level per-tenant parallelism above, but never with the auto-detect chain.
> Once any of them is called, the plug-service auto-detect branch is skipped and the supplied
> list/source/provider is used verbatim.
>
> The two modes are mutually exclusive and enforced at configuration time: calling
> `WithAutoDetect()` after any of these throws <c>InvalidOperationException</c> instead of
> silently ignoring the explicit source. Choose one mode per registration.

---

## Message Metadata

```csharp
// Option 1: explicit partName and PayloadId resolver
options.AddMetadata<MyMessage>(partName: "orders", getPayloadId: m => m.Id);

// Option 2: derive from IOutboxPublishable
options.AddMetadata<MyMessage>();

// Option 3: also supply a per-message trace id
options.AddMetadata<MyMessage>(
    partName: "orders",
    getPayloadId: m => m.Id,
    getTraceId: m => m.TraceId);
```

`trace_id` identifies the trace a message was published in, end to end. It is resolved per message
from `getTraceId`, then from `IOutboxPublishable.GetTraceId()`, then from the trace id of the ambient
activity (see *OpenTelemetry* below); a message that supplies none of them gets a v7 `Guid` generated
at publish time. Messages published together inside one ambient activity therefore share that
activity's trace id, and `GetByTraceIdAsync` returns all of them; supply an id per message if you need
a value unique to a single message. A caller that needs the id later must supply its own — `PublishBatchAsync`
returns the message count, not the generated ids. The id is persisted with the message, exposed as
`IOutboxContext.TraceId` during delivery, and can be looked up with
`IPgOutboxMessageTracker.GetByTraceIdAsync` in the PostgreSQL provider.

One publisher supports explicit trace ids for single messages and batches.

```csharp
IOutboxMessagePublisher publisher = provider.GetRequiredService<IOutboxMessagePublisher>();
await publisher.PublishAsync(order, tenantId: 1,
    options: new(TraceId: myTrace), cancellationToken: ct);
```

Options also accept a transaction `Context`. An explicit trace id applies to every message in the call.

## OpenTelemetry

The outbox emits activities on its own `ActivitySource`. It does not reference OpenTelemetry:
`ActivitySource` is part of the framework and the exporter lives in the application. By default,
Outbox creates no Activity without a listener.

Every name is optional. A name you leave unset is composed at runtime as
`{ApplicationName}.<suffix>`, where `ApplicationName` is the entry assembly name (or the application
domain name when there is no entry assembly). Two applications writing to one backend therefore stay
distinguishable with no registration code — for a `Billing.Api` process the source is
`Billing.Api.Sa.Outbox` and the publish span is `Billing.Api.outbox.publish`.

```csharp
// One prefix for every derived name. AddSaOutbox already registers the source, and the runtime
// assembly name is used when no prefix is set — the call below is only needed to choose one.
services.AddOutboxTelemetry(o => o.WithPrefix("Billing.Api"));
```

Explicit names override the derivation and are used verbatim; everything else keeps the prefix:

```csharp
services.AddOutboxTelemetry(o =>
{
    o.WithPrefix("Billing.Api");
    o.PublishSpanName = "billing.publish";   // no prefix, used as-is
    o.Enabled = false;                       // emit nothing at all
});
```

| Setting | Derived default for `ApplicationName = "Billing.Api"` |
|---|---|
| `SourceName` | `Billing.Api.Sa.Outbox` |
| `PublishSpanName` | `Billing.Api.outbox.publish` |
| `StoreSpanName` | `Billing.Api.outbox.store` |
| `MessageSpanName` | `Billing.Api.outbox.message` |

Register the **resolved** source name with the tracer provider — the one name that also has to be
repeated there:

```csharp
builder.Services.AddOpenTelemetry()
    .WithTracing(t => t
        .AddSource("Billing.Api.Sa.Outbox")      // telemetry.Names.SourceName
        .AddOtlpExporter());
```

| Span | Kind | Where | Attributes |
|---|---|---|---|
| publish | `Producer` | one per publish call | `outbox.part`, `outbox.tenant_id`, `messaging.batch.message_count` |
| store | `Client` | one per bulk write chunk | `outbox.operation` (`insert`), `outbox.provider`, `messaging.batch.message_count` |
| message | `Consumer` | automatic for single-message groups, manual for batches | `messaging.message.id`, `outbox.trace_id`, `outbox.attempt` |

The scheduled delivery tick and the per-tenant rent / settle calls are deliberately **not** spans:
one tick per consumer group per poll interval, times every tenant, would bury the real message traces.
Their signal — rented and processed counts, storage latency — belongs in metrics, not in trace data.

For groups configured with `WithMaxBatchSize(1)`, Outbox sets `Activity.Current` for the
duration of `ConsumeAsync`. The standard `HttpClient` forwards W3C `traceparent` automatically.
The previous Activity is restored on completion or failure.

Enable `PropagateWithoutListener` to propagate context without a listener or with
`Enabled = false`. When no span is created, this allocates a fallback Activity for each
message with a TraceId. The option defaults to false.

Batch consumers manage each message's context explicitly, even when a batch happens to
contain only one message.

```csharp
for (int i = 0; i < messages.Length; i++)
{
    var ctx = messages.Span[i];
    using Activity? span = telemetry.StartConsume(ctx);   // the trace the message was published in
    await HandleAsync(ctx, ct);
    ctx.Ok();
}
```

`OutboxTelemetry` is registered by `AddSaOutbox`; inject it to call `StartConsume`.

### Trace id equals the OpenTelemetry trace id

The trace id of a message is resolved in this order:

1. an explicit `traceId` from `PublishAsync`;
2. `AddMetadata`;
3. `IOutboxPublishable.GetTraceId()`;
4. the W3C trace id of the publish span — or of `Activity.Current` when no outbox span was sampled;
5. a generated v7 `Guid`.

Step 4 is what makes `IOutboxContext.TraceId` equal to the OpenTelemetry trace id of the request
that produced the message, with no application code. An id the caller set explicitly still wins.

`TraceId` is a `Guid`, and both it and the W3C trace id are 128 bits, so the conversion is lossless —
but it must go through hex:

```csharp
string hex = OutboxTraceIds.ToHex(traceId);            // 32 chars, as Jaeger/Tempo show it
Guid back = OutboxTraceIds.FromHex(headerValue);       // 32 hex chars or a GUID with hyphens
ActivityTraceId id = OutboxTraceIds.ToActivityTraceId(traceId);
```

Do not convert through `Guid.ToByteArray()`: a W3C trace id is big-endian and the `Guid` byte layout
is not, so the id silently changes. `OutboxTraceIds.TryFromHex` rejects 64-bit ids and arbitrary
strings instead of padding or hashing them, because a fabricated id cannot be looked up in the
system that emitted it.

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


Both `class` and `struct` payloads are accepted. For a value type, register its metadata
(`AddMetadata<T>()` when it implements `IOutboxPublishable`, or `AddMetadata<T>(partName, getter)`)
so the payload id is resolved through a typed delegate. An unregistered struct that implements
`IOutboxPublishable` still works, but its fallback path boxes the payload.
