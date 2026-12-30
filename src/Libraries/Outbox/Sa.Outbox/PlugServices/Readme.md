# PlugServices: the provider plug point

[Русский](Readme-ru.md)

[← Sa.Outbox](../Readme.md)

Implementing a provider? Start with the [provider guide](ProviderGuide.md). Use this page to look up contracts and routing decisions.

## Why

`Sa.Outbox` does not know where messages live. The whole storage is described by three contracts:

> One deliberate exception: `Sa.Outbox` ships an in-memory provider (`Sa.Outbox.InMemory`) as a
> reference implementation and a dev/test substitute. It implements the same three contracts and
> registers through the same `AddOutboxProvider`, so it is an example of the plug point, not a
> bypass of it — see ADR-0003.

| Contract | Core consumer | When |
|---|---|---|
| `IOutboxBulkWriter` | `OutboxMessagePublisher` | on every publish |
| `IOutboxDeliveryManager` | `DeliveryBatchReader` / `DeliveryBatch<TMessage>` | on every rent/return/extend |
| `IOutboxTenantDetector` | `TenantProvider` (optional) | when tenants are auto-detected |

Before this spec each provider package registered them by hand (`RemoveAll<T>().AddSingleton<T, Impl>()` in its own `Setup`), and the commented-out `IOutboxPlugin` gave nothing: the container could not report which provider was installed, a partial registration failed on the first publish/tick instead of at startup, and a second provider package silently overwrote the first.

The goal is a **thin metadata/registration layer**, with no change to the hot path or the public contracts.

## Scope

In:

- provider identity (name, version) and capability declaration;
- one-call registration of the three services;
- fail-fast: a duplicate provider and an incomplete registration are caught at startup;
- a diagnostics registry (`IOutboxProviderRegistry`).

Out (separate stages):

- health checks and `InitializeAsync` (option B) — since implemented, see *Follow-ups*;
- several providers in one container via keyed registrations (option C) — since implemented, see
  *Follow-ups*;
- changing the contracts (`InsertBulk`, `Memory<IOutboxContextOperations<T>>`, `IOutboxContextFactory`) — a separate major only.

## Execution flow

1. **Registration.** `AddSaOutboxUsingPostgreSql(...)` → provider services → `AddOutboxProvider(...)` → `AddSaOutbox(...)`. Order relative to the core does not matter: the registry is built lazily from `IEnumerable<OutboxProviderRegistration>`; a duplicate `Name` fails immediately.
2. **Startup.** The hosted validator first checks that every consumer group names a registered provider key, then resolves the registry of every registered provider: writer, delivery manager when groups exist, detector when the capability is declared. Failure aborts the start with the offending group/scope or the provider name in the message.
3. **PublishBatchAsync.** `IOutboxMessagePublisher` → `IOutboxBulkWriter`; `context` is passed through as before (the `PublishContext` flag only documents whether the provider honours it).
4. **Delivery.** `Sa.Schedule` tick → `DeliveryJob` → `DeliveryProcessor` → `TenantProvider` → `DeliveryTenant` → `DeliveryBatchReader` → `RentDelivery` → `DeliveryCourier` → `ReturnDelivery`.
5. **Tenants.** `AutoDetect` → `IOutboxTenantDetector`; otherwise `TenantSettings`.
6. **Shutdown.** The descriptor owns no resources; disposal stays with DI and the singletons.

## Compatibility

- Public contracts are unchanged; existing applications behave exactly as before.
- One provider per **provider key** (the key is the outbox scope key), and that is now enforced
  instead of "last one wins". Because the core ships keyed support, one container may host several
  providers under different keys; see the *Follow-ups* section.
- `Sa.Outbox.PlugServices.IOutboxPlugin` (commented out) is **removed**: the descriptor and the registry replace its role, while the services stay in DI.
- Keyed multi-provider support and health were follow-up stages and are implemented (see *Follow-ups*); the descriptor was shaped so `Name` could become a `ServiceKey` without breaking the API.

## Guides

- [Implement and validate a provider](Contract.md)
- [Route between keyed providers](Routing.md)
- [Check health, backlog and initialization](Health.md)
- [Migrate a provider to the 0.18 contract](Upgrading.md)
