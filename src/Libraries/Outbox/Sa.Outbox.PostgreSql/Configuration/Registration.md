# Connect the provider and bind options

[← Configuration](Readme.md) · [Русский](Registration-ru.md)

## IPgOutboxConfiguration

The public fluent surface received as the `configure` argument of `AddSaOutboxUsingPostgreSql(...)`.

| Method | Purpose |
|---|---|
| `WithMessageSerializer(Func<IServiceProvider, IOutboxMessageSerializer>)` | Replace the serializer with a factory resolved from DI |
| `WithMessageSerializer<TService>(TService instance)` | Replace the serializer with a pre-created instance |
| `WithMessageSerializer<TService>()` | Register a serializer type with DI-resolvable dependencies |
| `WithOutboxSettings(Action<IServiceProvider, PgOutboxSettings>?)` | Register a delegate that customizes `PgOutboxSettings` (table / migration / cleanup / consume) |
| `WithOutboxSettingsFromConfiguration(string)` *(extension)* | Bind the scalar part of `PgOutboxSettings` from an `IConfiguration` section (see `PgOutboxOptions`) |
| `WithPolling(Action<IServiceProvider, PgPollingSettings>?)` | Register polling defaults for every group (see `PgPollingSettings`); without this call the service is not registered at all |
| `WithPollingBudget(TimeSpan)` / `WithPollingProfile(PgPollingProfile)` *(extensions)* | Set the same profile from one number or a preset |
| `WithPollingFromConfiguration(string)` *(extension)* | Bind the polling profile from an `IConfiguration` section (see `PgPollingOptions`) |
| `WithDataSource(Action<IDataSourceBuilder>?)` | Configure the PostgreSQL data source (connection string): the section via `FromConfiguration`, the options pipeline via `Options(...)` |

All methods return the same `IPgOutboxConfiguration` for chaining.

### `WithMessageSerializer` — three overloads

A PostgreSQL serializer applies only to its key, including `OutboxScope.DefaultKey`. Providers without an override use the shared core serializer, which defaults to `JsonOutboxMessageSerializer`. A factory should create a fresh instance. DI disposes the singleton created by a factory or type registration. The caller owns a supplied instance.

### `WithOutboxSettings`

Takes an optional `Action<IServiceProvider, PgOutboxSettings>`. When the delegate is non-null it is stored as a singleton and later applied inside the `PgOutboxSettings` factory (see Registration order). The `IServiceProvider` parameter is available if you need to read other registered services while configuring (e.g. `IConfiguration`).

### `WithDataSource`

Takes an optional `Action<IDataSourceBuilder>` callback and delegates it to `AddSaPostgreSqlDataSource(...)` from `Sa.Data.PostgreSql` — the section comes via `FromConfiguration(...)`, the options pipeline via `Options(...)`; its [readme](../../../Data/Sa.Data.PostgreSql/Readme.md) covers the full pipeline (normalisation, validation, `ValidateOnStart()`). The only option is `ConnectionString`; pooling and other Npgsql options are configured inside the string itself (e.g. `Minimum Pool Size`, `Maximum Pool Size`, `Search Path`, `Timeout`). `Search Path` additionally drives the automatic schema inheritance of the outbox tables; an empty string reuses an `NpgsqlDataSource` registered in DI instead of opening a second pool.

### `WithPolling` and the presets

Sets **polling defaults for every consumer group** of the provider without repeating a `configure` callback on each `AddBatchConsumerSingleton`. These are defaults, not overrides: a group's section and its callback are applied later and win.

| Method | What it sets |
|---|---|
| `WithPollingBudget(TimeSpan)` | Everything from one number: the "published → processing started" SLA for an idle group |
| `WithPollingProfile(PgPollingProfile)` | A ready-made `Quiet` / `Balanced` / `Responsive` preset |
| `WithPolling((sp, s) => ...)` | Manual tuning of `PgPollingSettings` (including `WithBatchingWindow`, `WithPerTenantParallelism`, `Disable`) |
| `WithPollingFromConfiguration(path)` | Profile/budget/explicit values from an `IConfiguration` section (`PgPollingOptions`) |

```csharp
services.AddSaOutboxUsingPostgreSql(cfg => cfg
    .WithDataSource(ds => ds.Options(o => o.Configure(x => x.ConnectionString = cs)))
    .WithPollingBudget(TimeSpan.FromMinutes(1)));   // ≤ 1 min for every group
```

```jsonc
// appsettings.json — change the latency without a rebuild
{
  "Sa": {
    "Outbox": {
      "Pg": {
        "Polling": {
          "Budget": "00:01:00",
          // or "Profile": "Quiet",
          "Interval": "00:00:10"   // an explicit value wins over the profile/budget
        }
      }
    }
  }
}
```

```csharp
.WithPollingFromConfiguration("Sa:Outbox:Pg:Polling")
```

> If none of these methods is called, no `PgPollingSettings` is registered and the provider's behaviour is exactly the same as before (core `OutboxDefaults` + section + callback).

## PgOutboxSettings

The root settings object (public, sealed). All four properties are **get-only** and initialized with `new()`; you never replace a sub-settings object — you mutate it through its properties or fluent methods.

```
PgOutboxSettings
├── TableSettings    (PgOutboxTableSettings)    — schema, six tables, column names, fill factors
├── MigrationSettings (PgOutboxMigrationSettings) — partition-creation schedule
├── CleanupSettings   (PgOutboxCleanupSettings)  — partition-dropping schedule
└── ConsumeSettings   (PgOutboxConsumeSettings)  — per-consumer-group minimum offsets
```

| Property | Type | Default | Description |
|---|---|---|---|
| `TableSettings` | `PgOutboxTableSettings` | `new()` | Schema and all six outbox tables (names, columns, fill factors) |
| `MigrationSettings` | `PgOutboxMigrationSettings` | `new()` | How often and how far ahead partition migration runs |
| `CleanupSettings` | `PgOutboxCleanupSettings` | `new()` | How often old partitions are dropped and the retention window |
| `ConsumeSettings` | `PgOutboxConsumeSettings` | `new()` | Minimum offsets per consumer group |

> Note: the class XML comment also mentions "serialization, caching" — there are no such sub-settings in this class; that wording is stale.

### Settings from configuration — `PgOutboxOptions`

The scalar part can live in `appsettings.json` instead of code:

```jsonc
{
  "Sa": {
    "Outbox": {
      "Pg": {
        "Schema": "messaging",
        "Tables": {
          "TaskQueue": { "TableName": "outbox", "FillFactor": 70 },
          "Message":   { "TableName": "outbox__msg$" }
        },
        "Migration": { "ForwardDays": 3, "ExecutionInterval": "06:00:00" },
        "Cleanup":   { "DropPartsAfterRetention": "30.00:00:00", "CleanupMode": "Drop" }
      }
    }
  }
}
```

```csharp
.AddSaOutboxUsingPostgreSql(cfg => cfg
    .WithDataSource(...)
    .WithOutboxSettingsFromConfiguration("Sa:Outbox:Pg"))
```

Only the scalar surface is bound: `Schema`, `UseDefaultPartition`, the six table names and fill factors, and the migration/cleanup schedules. Column definitions (`Fields.*`) stay in code — they are raw SQL fragments spliced into DDL verbatim. A missing section is a no-op; an unusable value (for example a `FillFactor` outside 10–100) fails at startup during validation.
