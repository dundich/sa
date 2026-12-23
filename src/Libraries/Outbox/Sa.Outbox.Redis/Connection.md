# Connect Redis and isolate providers

[← Sa.Outbox.Redis](Readme.md) · [Русский](Connection-ru.md)

## Connection

Resolved lazily, on the first command, in this order:

1. `WithDatabase(IDatabase)` / `WithDatabase(Func<IServiceProvider, IDatabase>)`
2. `WithConnectionMultiplexer(IConnectionMultiplexer)` / its factory overload
3. an `IDatabase` the application registered in the container (before
   `AddSaOutboxUsingRedis`); the default provider's own unkeyed alias does not count, so a keyed
   provider never borrows it
4. an `IConnectionMultiplexer` already registered in the container
5. a connection string: `WithConnectionString("…")`, or the `ConnectionStrings:Redis` entry

Only the connection-string path creates the multiplexer, and only that path disposes it. A
multiplexer or database handed in by the application (or registered in DI) belongs to the caller and
is never disposed by the Outbox, so it can be shared with caching, SignalR, etc.

## Turning the provider off

`WithEnabled(false)` is a **registration** switch, not a runtime flag:

```csharp
services.AddSaOutboxUsingRedis(cfg => cfg
    .WithEnabled(configuration.GetValue("Outbox:Redis:Enabled", true))
    .WithConnectionString("localhost:6379"));
```

The call still runs the configuration callback, but nothing is applied to the container: no settings,
no connection (multiplexer, database or factory), no serializer or poison override, no consumer groups
and no `Sa.Schedule` jobs. `Enabled` is `true` by default; a disabled provider leaves no trace in DI,
so the registration can stay in code for every environment and be switched off by configuration.
Providers registered under other keys are unaffected. In the split form (`AddSaOutbox` + this call)
the core still registers the consumer groups, so a disabled provider makes the startup scope-key
check fail and names those groups — skip `AddSaOutbox` too, or use the one-call form.

## Registering the same key twice

A repeated `AddSaOutboxUsingRedis(..., scopeKey)` for one key is tolerated: the provider contracts,
the startup validator, the layout guard, the consumer-group registrations and the schedule
deduplicate. The outbox-settings callbacks of the last registration replace the ones recorded before,
so they run once — not once per registration. The **first** connection registration owns the
`IDatabase`, so register the connection once.

## Settings

Settings layers, keys, retention and poison-message handling — in a separate document:
[Configuration/Readme.md](Configuration/Readme.md).

## Several providers in one container

`AddSaOutboxUsingRedis` takes a provider key (also the `scopeKey`), so one container can host several
Redis outboxes — each with its own connection, settings, schedule and consumer groups:

```csharp
services
    .AddSaOutboxUsingRedis(
        "cache",                                     // provider key
        r => r.WithConnectionString("cache"),
        outbox => outbox.WithDeliveries(d => d.AddBatchConsumerSingleton<CacheConsumer, CacheEvent>("cache_events")))
    .AddSaOutboxUsingRedis(
        "billing",
        r => r.WithConnectionString("billing"),
        outbox => outbox.WithDeliveries(d => d.AddBatchConsumerSingleton<InvoiceConsumer, Invoice>("invoices")));

var cache = sp.GetRequiredService<IOutboxPublisherResolver>().GetPublisher("cache");
```

- Settings, named options, `IDatabase` and every command are per provider; `WithOutboxSettings` /
  `WithConfiguration` apply to their own key only. `WithMessageSerializer` is keyed too: it affects
  this provider only, and a provider without one follows the container-level serializer (the core
  JSON serializer is the last fallback).
- A provider registered under a non-default key without its own prefix automatically gets a
  `:{providerKey}` suffix (`sa:outbox:cache:...`), so two providers on one Redis database never
  collide.
- Without a key (`AddSaOutboxUsingRedis(cfg)`) everything behaves as before: default key `outbox`,
  prefix `sa:outbox`, unkeyed aliases for `IDatabase`/settings/publisher.
- The startup `RedisMultiProviderGuard` fails when two providers point at the same endpoint and
  database with the same prefix (every message would be delivered twice); an explicit
  `IDatabase`/`IConnectionMultiplexer` factory is not checked — its endpoint is unknown until it runs.
- Tenants are shared per container, and consumer group ids may repeat (composite keys).
