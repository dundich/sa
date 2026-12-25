# InMemory: the reference provider

[Русский](Readme-ru.md)

[← Sa.Outbox](../Readme.md)

An in-memory implementation of the outbox plug point that lives inside the `Sa.Outbox` package. It is
two things at once:

- a **development and test substitute** for a real store — no infrastructure, no connection string,
  no schema, so publish → rent → consume → acknowledge runs without Docker;
- the **reference implementation** of the plug point: the provider is a few hundred lines, readable
  in one sitting, and answers "what does a provider actually have to do?".

It is deliberately **not** a production provider — see [Limitations](#limitations). For the pipeline
it plugs into, see [`../Delivery/Readme.md`](../Delivery/Readme.md); for the contracts themselves,

[`../PlugServices/Readme.md`](../PlugServices/Readme.md). To build your own provider from this
example, follow [`../PlugServices/ProviderGuide.md`](../PlugServices/ProviderGuide.md).

## Quick start

```csharp
services.AddSaOutboxUsingInMemory(
    configure: settings => settings.Capacity = 1_000,   // 0 = unlimited (the default)
    configureOutbox: builder => builder
        .WithTenants((_, tenants) => tenants.WithTenantIds(1, 2))
        .WithDeliveries(deliveries => deliveries.AddBatchConsumerSingleton<MyConsumer, MyMessage>("group")));
```

`AddSaOutboxUsingInMemory(configure, scopeKey)` is the single-provider form; the overload with
`configureOutbox` also registers the core. A disabled provider (`Enabled = false`) registers nothing:
no store, no contracts, no schedule.

## Limitations

- **No durability.** Everything, including `Pending` and unfinished `Processing` messages, is gone
  when the process exits.
- **No cross-process or cross-node delivery.** One provider instance serves one process, so it is
  not a substitute for a shared store in a scaled-out deployment.
- **No publish context.** There is no transaction to enlist into, so passing one throws
  `NotSupportedException` instead of silently ignoring the guarantee.
- **No persisted errors, poison queue, retention or trimming.** The final status and message stay on
  the record; `Capacity` is a fail-fast guard against unbounded growth, not retention.
- **No health probe, warm-up, migrations or partitioning** — there is no schema and nothing to
  migrate, and the provider reports itself healthy by not having a check.
- **Uses the core serializer.** Both contracts resolve the unkeyed `IOutboxMessageSerializer`, so a
  provider-specific keyed serializer does not apply here.

> The in-memory provider is **not** a production provider. It exists so the pipeline can be exercised
> without a database and so a provider author has a few-hundred-line example instead of a
> several-thousand-line one.

## Guides

- [Build a complete in-memory consumer](Registration.md)
- [Retries, cancellation and internals](Delivery.md)

## PublishBatchDetailedAsync

Serialization precedes insertion of the entire chunk. A serialization error gives
`Rejected / InvalidInput` for that input and `Rejected / NotAttempted` for its peers.
Capacity refusal gives `Rejected / StorageRejected` for the whole chunk. Earlier writes remain.
