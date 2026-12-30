# Sa.Outbox

[Русский](Readme-ru.md)

Publish a message now and let a consumer process it later. Start in memory to see the full round trip without a database. The queue is lost when the process exits.

## First run

From the repository root with the .NET 10 and 11 SDKs

```bash
dotnet run --project src/Samples/InMemoryOutbox.ConsoleApp
```

The consumer acknowledges four messages from two tenants. The program prints `All messages delivered` and exits.

## In your application

For a new .NET 10 console project, install `Sa.Outbox` and `Microsoft.Extensions.Hosting`.

```bash
dotnet add package Sa.Outbox
dotnet add package Microsoft.Extensions.Hosting
```

Replace `Program.cs` and run `dotnet run`. Expect `order-42` in the console. Stop the host with Ctrl+C.

```csharp
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Sa.Outbox;
using Sa.Outbox.Delivery;
using Sa.Outbox.InMemory;
using Sa.Outbox.Publication;

var builder = Host.CreateApplicationBuilder(args);
builder.Services.AddSaOutboxUsingInMemory(
    configure: options => options.Capacity = 1000,
    configureOutbox: outbox => outbox
        .WithTenants((_, tenants) => tenants.WithTenantIds(1))
        .WithMetadata((_, types) => types.AddMetadata<OrderCreated>("orders", m => m.Id))
        .WithDeliveries(groups => groups.AddConsumer<OrderCreated>("print")
            .WithInterval(TimeSpan.FromSeconds(1))
            .StartImmediately()
            .Run(static (message, ct) =>
            {
                Console.WriteLine(message.Id);
                return ValueTask.CompletedTask;
            })));

using var host = builder.Build();
var publisher = host.Services.GetRequiredService<IOutboxMessagePublisher>();
await publisher.PublishAsync(new OrderCreated("order-42"), tenantId: 1);
await host.RunAsync();

public sealed record OrderCreated(string Id);
```

`PublishAsync` reports acceptance by the provider. Outbox acknowledges a successful handler call and retries ordinary failures while attempts remain. A retry can deliver the same message again, so make the handler idempotent.

For Native AOT, register a source-generated serializer with `WithMessageSerializer`.

## Delivery architecture

Manual reads with `AddReader` and scheduled delivery with `AddConsumer` or `AddBatchConsumer` share the same rental mechanism. This is the path of a nonempty batch through confirmation.

```text
              Manual read                          Scheduled delivery
                                                DeliveryJob.ExecuteAsync
                                                           ↓
       IOutboxReader<T>.ReadAsync          DeliveryProcessor.ProcessMessages
                   ↓                                       ↓
     OutboxReader<T>.ReadCoreAsync           DeliveryTenant.ProcessInTenant
                   └───────────────────┬───────────────────┘
                                       ↓
                         DeliveryBatchReader.ReadAsync
                    IDeliveryBatcher.CalculateBatchSizeAsync
                      IOutboxDeliveryManager.RentDelivery
                                       ↓
                                DeliveryBatch<T>
                   ┌───────────────────┴───────────────────┐
                   ↓                                       ↓
        IOutboxBatch<T>.Messages                DeliveryCourier.Deliver
                   ↓                                       ↓
            Application code              DeliveryLifetimeInvoker.ConsumeInScope
                                                           ↓
                                            IConsumer<T> / IBatchConsumer<T>
                   ↓                                       ↓
        IOutboxBatch<T>.AckAsync          DeliveryBatch<T>.FinishScheduledAsync
                   └───────────────────┬───────────────────┘
                                       ↓
                          DeliveryBatch<T>.FinishAsync
                     IOutboxDeliveryManager.ReturnDelivery
                                       ↓
                         PostgreSQL / Redis / InMemory
```

During processing and confirmation, `DeliveryBatch` renews the lease through `IBatchLeaseRenewer.RenewBatchAsync` or `IOutboxDeliveryManager.ExtendDeliveryAsync`. Manual callers observe `LeaseToken` and call `AckAsync`. For scheduled delivery, `DeliveryTenant` passes the token to the handler and completes the batch.

Closing a batch without acknowledgement skips `ReturnDelivery`. Once renewal stops, the provider releases local state through `DiscardDelivery` before the contexts and buffer return to their pools. [Delivery details](Delivery/Readme.md).

## Manual batch reading

Register a group in the provider configuration. This group has no scheduled handler and defaults to a zero batching window.

```csharp
.WithDeliveries(groups => groups.AddReader<OrderCreated>("billing"))
```

Poll once from your own loop. For multiple groups of the same type or a named provider, use `GetRequiredKeyedService<IOutboxReader<OrderCreated>>(new OutboxGroupKey(providerKey, "billing"))`.

```csharp
var reader = host.Services.GetRequiredService<IOutboxReader<OrderCreated>>();
await using var batch = await reader.ReadAsync(tenantId: 1, batchSize: 4096, cancellationToken: ct);
foreach (var message in batch.Messages.Span)
{
    ct.ThrowIfCancellationRequested();
    batch.LeaseToken.ThrowIfCancellationRequested();
    Console.WriteLine(message.Payload.Id);
}
await batch.AckAsync(ct);
```

- Omit `batchSize` to use the group's maximum. An explicit size overrides it for one call. An empty or paused queue returns an empty batch. Add an idle delay in your loop.
- The read token covers acquisition. The batch renews its lease automatically. Stop processing if `LeaseToken` is cancelled. Pass the application token to ACK.
- `AckAsync` persists explicit outcomes such as `Postpone` and `Warn` and marks untouched messages successful. Only acknowledge after processing the entire batch. Disposal without ACK stops renewal and leaves messages available for redelivery after expiry.
- The memory and contexts are borrowed until ACK or disposal starts. A nonempty batch accepts one ACK attempt. Lease loss or partial confirmation raises an exception. Some writes may have succeeded, so keep processing idempotent.

## Per-message publication results

Use `PublishBatchDetailedAsync` to match failures to inputs. Use `PublishBatchAsync` for
a count of accepted writes. In the example, `ct` is the caller's cancellation token.

```csharp
OrderCreated[] messages = [new("order-42"), new("order-43")];
var results = await publisher.PublishBatchDetailedAsync(messages, tenantId: 1, cancellationToken: ct);

foreach (var row in results)
{
    if (row.Status == OutboxPublishStatus.Accepted) continue;
    Console.WriteLine($"{row.InputIndex} {row.Input.Id} {row.Status} {row.Reason} {row.Error?.Message}");
}

var skipped = results
    .Where(row => row.Reason == OutboxRejectionReason.NotAttempted)
    .Select(row => row.Input)
    .ToArray();
```

| Status | Reason | Meaning |
|---|---|---|
| `Accepted` | `null` | Storage acknowledged the write. A caller-owned transaction still needs to commit |
| `Rejected` | `InvalidInput` | Tenant selection, metadata extraction or serialization failed for this input |
| `Rejected` | `StorageRejected` | Storage refused the write or rolled it back with its chunk |
| `Rejected` | `NotAttempted` | Publication stopped before writing this input |
| `Unknown` | `null` | Storage may have written the message. Verify or deduplicate before retrying |

The returned `OutboxPublishResult<TMessage>[]` follows original enumeration order.
`InputIndex` is zero-based and `Input` is the original reference or value. Repeated
references have separate positions. `TenantId`, `PayloadId` and `TraceId` become available
as preparation progresses. Earlier failures may leave them null or `Guid.Empty`.
Use `Error` for diagnostics and `Status` and `Reason` for decisions.

Pass `m => m.TenantId` instead of a fixed tenant, or call
`publisher.PublishBatchDetailedAsync(messages, ct)` for `IOutboxPublishable`.
Tenants are resolved before writing and processed in first-seen order. Within each
tenant, messages remain in input order. The first unsuccessful chunk of up to
`MaxBatchSize` stops subsequent chunks. Earlier accepted chunks are not rolled back automatically.

Cancellation throws `OperationCanceledException` without a partial report. Previously
accepted writes may remain. Unsupported contexts and invalid call arguments still throw.
Acceptance by storage gives no guarantee of delivery to a consumer.

## Guides

[Browse the guides on GitHub](https://github.com/dundich/Sa/tree/main/src/Libraries/Outbox/Sa.Outbox)

- [Run handlers, DI and batches](Configuration/Handlers.md)
- [Compare storage providers](Providers.md)
- [In-memory provider](InMemory/Readme.md)
- [PostgreSQL](../Sa.Outbox.PostgreSql/Readme.md)
- [Redis Streams](../Sa.Outbox.Redis/Readme.md)
- [Consumer settings](Configuration/Readme.md)
- [HTTP and tracing](Configuration/Tracing.md)
- [Understand delivery and result codes](Delivery.md)
- [Read metrics and configure delivery](Monitoring.md)
- [Write a custom provider](ProviderContract.md)
- [Migrate to 0.23](Upgrading.md)

## PostgreSQL operations

[Connect via appsettings.json](../Sa.Outbox.PostgreSql/QuickConfig.md) · [Retention and delivery guards](../Sa.Outbox.PostgreSql/Retention.md) · [Cursor lag by group](../Sa.Outbox.PostgreSql/Cursors.md) · [Metric profiles and Sa.Otel](../Sa.Outbox.PostgreSql/Signals.md)

## Storage providers

Use `OutboxProviderContext` for registered routes and the effective automatic tenant detector.
An empty route list can indicate incomplete registration. Treat it as insufficient evidence for cleanup.
`IOutboxConsumerGroupCatalog` exposes settings per provider and group. Implement `IBatchLeaseRenewer`
when the storage can count renewed leases for the exact batch.

Resolve `OutboxProviderMetrics.Resolve(services, key)` when constructing the provider. It returns null
without telemetry. Register optional `OutboxMetricPolicy` and `IOutboxSampler` singletons under the same key.
Keep sampler snapshots immutable during collection. Providers using `AddSaOutboxProviderTelemetry`
must agree on shared telemetry options.

## License

MIT

## Publication time

Direct IOutboxBulkWriter callers use OutboxWriteTarget instead of OutboxPartInfo in the batch. The provider stamps every call from its trusted TimeProvider, including resubmitted batches. Replace the clock for tests. Keep business dates in the payload. Direct database writes bypass this contract.
