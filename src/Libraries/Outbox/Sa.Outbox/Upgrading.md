# Migrate to 0.23

[← Sa.Outbox](Readme.md) · [Русский](Upgrading-ru.md)

## Migrating to 0.23

### Consumers and DI

To retain batch processing, keep the same group IDs and `ConsumeAsync` body. Change these three names.

| Before 0.23 | From 0.23 |
|---|---|
| `IConsumer<T>` | `IBatchConsumer<T>` |
| `AddDeliveryScoped` | `AddBatchConsumer` |
| `AddDelivery` | `AddBatchConsumerSingleton` |

For individual messages, [choose a consumer and lifetime](Configuration/Readme.md). Rebuild applications and libraries that use consumers.

### Tracing and publication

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
