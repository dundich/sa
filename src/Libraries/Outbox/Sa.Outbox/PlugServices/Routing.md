# Route between keyed providers

[← PlugServices: the provider plug point](Readme.md) · [Русский](Routing-ru.md)

## Keyed multi-provider (C)

## Goal

Several outbox providers in one container: for example `billing` on PostgreSQL and `audit` on a
different PostgreSQL schema (Redis follows in slice 2). Each provider has **its own** storage,
schedule, migrations/cleanup, tenant set and consumer groups.

## Decisions

1. **Provider key = `scopeKey`.** One provider = one `Sa.Schedule` = one `Sa.Partitional.PostgreSql`
   module. The classic `AddSaOutboxUsingPostgreSql(...)` uses `OutboxScope.DefaultKey` (`"outbox"`)
   and is unchanged.
2. **Metadata and serializer stay shared**: they describe the message format, not the storage.
3. **Tenants are per provider**: `WithTenants` inside the provider's `configureOutbox` registers
   `TenantSettings` under the provider key.
4. **One message type may be published to several providers** — two independent at-least-once flows
   sharing the metadata.
5. **A group is bound to a provider through its `configureOutbox`**, so it cannot be attached to a
   foreign storage by accident.
6. **Consumer-group sections are application-wide** — `Outbox:DeliveryGroups:{group}` by default,
   changed or disabled by `IOutboxBuilder.WithDeliveryConfigurationSection`; the prefix is not
   derived from the provider key. Provider-level settings sections (polling via
   `WithPollingFromConfiguration`, Redis options via `WithConfiguration`) are passed explicitly per
   registration, so each provider can point at its own path.
7. **Consumer group ids may repeat across providers** since slice 3: the settings registry, idle
   states, the delivery job and the consumer cache are addressed by `OutboxGroupKey(providerKey,
   groupId)`, and the string overloads throw an ambiguity error while the id is not unique.

## API

```csharp
services
    .AddSaOutboxUsingPostgreSql(
        "billing",                                   // provider key == scope key
        pg => pg.WithDataSource(ds => ds.Options(o => o.Configure(x => x.ConnectionString = billingCs))),
        outbox => outbox
            .WithDeliveries(d => d.AddBatchConsumerSingleton<InvoiceConsumer, Invoice>("invoices")))
    .AddSaOutboxUsingPostgreSql(
        "audit",
        pg => pg.WithDataSource(ds => ds.Options(o => o.Configure(x => x.ConnectionString = auditCs))),
        outbox => outbox
            .WithDeliveries(d => d.AddBatchConsumerSingleton<AuditConsumer, AuditEvent>("audit_events")));
```

Publishing:

```csharp
IOutboxMessagePublisher billing = sp.GetRequiredKeyedService<IOutboxMessagePublisher>("billing");

sp.GetRequiredService<IOutboxPublisherResolver>().GetPublisher("billing").PublishAsync(invoice, tenantId: 1);
```

## What is keyed

| Layer | Registration |
|---|---|
| `IOutboxBulkWriter`, `IOutboxDeliveryManager`, `IOutboxTenantDetector` | keyed by provider key |
| `IOutboxMessagePublisher`, `OutboxPublishSettings` | keyed (plus an unkeyed alias for the default key) |
| `IOutboxProviderRegistry` | keyed per provider + aggregate `IOutboxProviders` |
| `IDeliveryGroupOptionsProvider`, `PgPollingSettings`, `PgOutboxSettings`, `IPgDataSource`, `SqlOutboxBuilder`, commands, loader, type resolver | keyed per provider (PG) |
| `TenantSettings` | keyed per provider |
| `IScheduleSettings` / `IScheduler` / `IPartitionManager` | keyed by `scopeKey` — already |
| `IOutboxMessageMetadataProvider`, `IOutboxMessageSerializer` | shared |
| `IBatchConsumer<T>` | keyed by group id (uniqueness validated) |

The default provider (`"outbox"`) additionally registers an unkeyed `IOutboxMessagePublisher` alias,
so existing code injecting the publisher without a key keeps working.

## Delivery routing

`OutboxConsumerSettings.ProviderKey` and `OutboxMessageFilter.ProviderKey` carry the provider key.
`DeliveryBatchReader`/`DeliveryProcessor` resolve the keyed `IOutboxDeliveryManager` and `ITenantProvider`
through an internal `IOutboxStorage` router. Public pipeline signatures do not change.

## Slices

1. **Slice 1 (implemented):** core plumbing + PostgreSQL. Two PG providers (different schemas)
   publish and deliver independently.
2. **Slice 2 (implemented):** Redis — keyed settings (`RedisOutboxSettings`, provider-prefixed stream
   keys), keyed commands and registration.
3. **Slice 3 (implemented):** per-provider health and composite `(providerKey, groupId)` keys for
   `IBatchConsumer<T>`/the manager/idle state.

## Invariants

- The guarantees are the same and **per provider**: at-least-once, ordering in `(tenant, part, type)`,
  DLQ/poison, lookback.
- No distributed transactions across providers, no load-based routing.
- Single-provider applications do not change: default key, publisher alias, previous sections.

## Tests

- two PG providers with different schemas: publish to each, independent delivery, independent
  migrations/cleanup; the PG layout guard catches identical tables;
- PostgreSQL and Redis in one container: publish to each, health over both, group-to-provider
  binding (`Sa.Outbox.MultiProviderTests`);
- composite keys: the same group id under two providers, a composite `Get`, the ambiguity error of
  the string API;
- the default-key PG/Redis paths behave as before (all existing suites);
- a duplicate provider key fails at startup; `IOutboxPublisherResolver.GetPublisher(unknown)` — clear error.

## Status

- **Slice 1 is implemented** (core + PostgreSQL).
- **Slice 2 is implemented** (Redis): settings, options and `WithOutboxSettings`/`WithConfiguration`
  actions are per provider (named options), `IDatabase` / `IRedisOutboxConnectionProvider` /
  connection options are keyed, commands and contracts are keyed, the poison handler is keyed with an
  unkeyed default and keyed precedence, and `IOutboxProviderRegistry` is keyed. For a non-default key
  the key prefix automatically gets a `:{providerKey}` suffix unless the configuration set its own, so
  two providers on one Redis database never collide. The one-call
  `AddSaOutboxUsingRedis(cfg, outbox, key)` overload was added.
- **Slice 3, part 1 (health) is implemented**: keyed `IOutboxProviderHealth` (PG `SELECT 1`, Redis
  `PING`) and the `IOutboxHealth` aggregate (stamps the key, measures latency, never fails on a
  throwing check).
- **Backlog probe is implemented**: keyed `IOutboxBacklogProbe` (PostgreSQL: one `SqlTrackBacklog`
  statement per group over every tenant of the provider) feeds the `outbox.backlog.messages` and
  `outbox.delivery.age` gauges; a provider without one publishes no series.
- **Slice 3, part 2 (composite keys) is implemented**: `OutboxGroupKey(providerKey, groupId)` for the
  settings registry, idle states, the delivery job and the consumer cache; composite
  `IOutboxConsumerManager` overloads; `IBatchConsumer<T>` keyed by the composite key with a string alias
  for the default key. The string methods work while the id is unambiguous and throw an ambiguity
  error otherwise.
- **Provider warm-up is implemented:** a keyed `IOutboxProviderInitializer` (PG `SELECT 1`, Redis
  `PING`) plus a memoized per-provider gate that `DeliveryJob` awaits before its first cycle; a
  warm-up failure goes through the job's error policy.
- **Provider on/off switch is implemented:** `WithEnabled(false)` on `IPgOutboxConfiguration` /
  `IRedisOutboxConfiguration` is a *registration* switch — the configurator records its intents but
  commits nothing, so no settings, no connection/`ValidateOnStart`, no groups and no schedule reach
  the container. `Enabled` defaults to `true`, so existing applications are unchanged.
- **PG migration guard:** `PgMultiProviderGuard` fails the start when two PG providers point at the
  same tables (double delivery); the 0.17 → 0.18 migration section lives in the
  [PG readme](../../Sa.Outbox.PostgreSql/Upgrading.md#migrating-017--018-existing-deployments).

- **Tenants are per provider**: `WithTenants` inside a provider's `configureOutbox` registers a
  keyed `TenantSettings`; the default provider's settings act as the shared fallback. Auto-detection
  resolves the provider's keyed detector, while a detector registered without a key is an explicit
  global override. `IOutboxPartitionalSupport` (migration/cleanup) is keyed too, so every provider
  creates partitions for its own tenants.

Constraints: provider-internal services are resolved keyed, so user extensions registered as a type
must use the factory overloads; two Redis providers with the same endpoint/database/prefix are caught
by the startup `RedisMultiProviderGuard` (an explicit `IDatabase`/`IConnectionMultiplexer` factory
remains unchecked — its endpoint is unknown before it runs).
