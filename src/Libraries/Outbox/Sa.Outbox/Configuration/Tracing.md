# Propagate traces through HTTP and Outbox

[← Configuration](Readme.md) · [Русский](Tracing-ru.md)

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

For `IConsumer<T>` and `IBatchConsumer<T>` with `WithMaxBatchSize(1)`, Outbox sets `Activity.Current` for the
duration of `ConsumeAsync`. The standard `HttpClient` forwards W3C `traceparent` automatically.
The previous Activity is restored on completion or failure.

Enable `PropagateWithoutListener` to propagate context without a listener or with
`Enabled = false`. When no span is created, this allocates a fallback Activity for each
message with a TraceId. The option defaults to false.

Batch consumers with `MaxBatchSize > 1` manage each message's context explicitly, even when a batch happens to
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
For `IConsumer<T>` at any fetch size and `IBatchConsumer<T>` with `WithMaxBatchSize(1)`, Outbox automatically opens an Activity around `ConsumeAsync`.
If the consumer already calls `StartConsume`, remove that call or set
`AutoStartConsumerSpan = false` to avoid duplicate spans.
Batch consumers with `MaxBatchSize > 1` call `using var span = telemetry.StartConsume(message);` inside their loop.
To propagate TraceId to `HttpClient` and subsequent `PublishAsync` calls without a listener,
use `services.AddOutboxTelemetry(o => o.PropagateWithoutListener = true);`.
Legacy records and mismatched TraceIds use a placeholder parent in the message's
trace. Outbox does not propagate `tracestate` or baggage.


Both `class` and `struct` payloads are accepted. For a value type, register its metadata
(`AddMetadata<T>()` when it implements `IOutboxPublishable`, or `AddMetadata<T>(partName, getter)`)
so the payload id is resolved through a typed delegate. An unregistered struct that implements
`IOutboxPublishable` still works, but its fallback path boxes the payload.
