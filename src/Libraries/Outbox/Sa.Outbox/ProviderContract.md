# Write a custom provider

[← Sa.Outbox](Readme.md) · [Русский](ProviderContract-ru.md)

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

> **Consumer ownership.** The `messages` memory passed to `IBatchConsumer<T>.ConsumeAsync` and every context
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

## Detailed write outcomes

Implement `IOutboxBulkWriter.InsertBulkDetailedAsync` for `PublishBatchDetailedAsync`.
Return exactly one `OutboxWriteResult` per chunk position in input order. Payload and
trace IDs may repeat. Set `Reason` only for `Rejected`. Include the original exception
in `Error` for `Rejected` and `Unknown`. Leave both fields null for `Accepted`.

The default implementation calls `InsertBulk` once. A matching count gives `Accepted`.
Any other count, a malformed report or an unidentified storage failure gives `Unknown`
for the whole chunk. The publisher does not retry or fall back to individual writes.
Custom implementations of `IOutboxMessagePublisher` must explicitly implement the
detailed method to support it.
