# Disable a provider or extend its settings

[← Setup walkthrough](Readme.md) · [Русский](Registration-ru.md)

## Turning the provider off

`WithEnabled(false)` is a **registration** switch, not a runtime flag:

```csharp
services.AddSaOutboxUsingPostgreSql(pg => pg
    .WithEnabled(configuration.GetValue("Outbox:PostgreSql:Enabled", true))
    .WithDataSource(...));
```

The call still runs the configuration callback, but nothing is applied to the container: no settings,
no keyed data source (so `ValidateOnStart` cannot fail on an absent connection string), no serializer
or poison override, no consumer groups and no `Sa.Schedule` jobs. `Enabled` is `true` by default; a
disabled provider leaves no trace in DI, so the registration can stay in code for every environment
and be switched off by configuration. Providers registered under other keys are unaffected. In the
split form (`AddSaOutbox` + this call) the core still registers the consumer groups, so a disabled
provider makes the startup scope-key check fail and names those groups — skip `AddSaOutbox` too, or
use the one-call form.

## Registering the same key twice

A second enabled registration with the same key throws `InvalidOperationException`.
Additional storage and polling callbacks run in registration order before validation.
Set the connection, serializer and poison handler at registration.

```csharp
services.AddSaOutboxUsingPostgreSql("orders", pg => pg
    .WithConnectionString(connectionString)
    .WithSchema("sales")
    .WithTablePrefix("events"));

services.ConfigureSaOutboxPostgreSql(
    configure: (_, settings) => settings.Partitions.Message.DropAfter(TimeSpan.FromDays(30)).RequireCompletedDeliveries(),
    configurePolling: (_, polling) => polling.WithPerTenantParallelism(2),
    scopeKey: "orders");
```

A data source another module registered under the same key is shared, not duplicated: a bare
`WithDataSource()` borrows it. `WithDataSource(configure)` is an explicit connection intent and is
applied to that key; if the other module already configured it, `AddSaPostgreSqlDataSource` reports
the duplicate instead of the outbox silently keeping the other connection.
