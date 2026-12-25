# Route tenants and register message types

[← Configuration](Readme.md) · [Русский](Routing-ru.md)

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
a value unique to a single message. `PublishBatchAsync` returns the accepted count.
`PublishBatchDetailedAsync` includes the resolved trace id for each prepared input. The id is persisted with the message, exposed as
`IOutboxContext.TraceId` during delivery, and can be looked up with
`IPgOutboxMessageTracker.GetByTraceIdAsync` in the PostgreSQL provider.

One publisher supports explicit trace ids for single messages and batches.

```csharp
IOutboxMessagePublisher publisher = provider.GetRequiredService<IOutboxMessagePublisher>();
await publisher.PublishAsync(order, tenantId: 1,
    options: new(TraceId: myTrace), cancellationToken: ct);
```

Options also accept a transaction `Context`. An explicit trace id applies to every message in the call.
