# Register one or more databases

[← Sa.Data.PostgreSql](Readme.md) · [Русский](Registration-ru.md)

## Registration (DI)

### With DI

`AddSaPostgreSqlDataSource` takes the standard options callback, so configuration goes through `Configure` / `PostConfigure` / `Validate` like any other options type — not through a bespoke overload:

```csharp
services.AddSaPostgreSqlDataSource(b => b
    .Options(ob => ob.Configure(o => o.ConnectionString = "Host=db;Database=mydb;Username=usr;Password=pwd")));

// Usage:
var dataSource = serviceProvider.GetRequiredService<IPgDataSource>();
```

The connection string is the main option. Pooling, the connect timeout, and search path are configured inside the string itself (e.g. `Host=…;Minimum Pool Size=5;Maximum Pool Size=100;Search Path=storage;Timeout=15`).

`ApplicationName` is a separate option rather than only the `Application Name` keyword inside the string, so the name can sit next to the string in configuration and override what the string carries:

```csharp
services.AddSaPostgreSqlDataSource(b => b
    .Options(ob => ob.Configure(o =>
    {
        o.ConnectionString = "Host=db;Database=mydb;Username=usr;Password=pwd";
        o.ApplicationName = "orders-api";
    })));

// appsettings.json:
// { "Postgres": { "ConnectionString": "Host=…", "ApplicationName": "orders-api" } }
```

The value becomes `application_name` in `pg_stat_activity` / `current_setting('application_name')`. `null` or whitespace leaves the connection string untouched, so the `Application Name` keyword (or the Npgsql default) still applies; a non-empty value overrides that keyword while every other keyword — pooling, connect timeout, `Search Path` — is preserved. When `ConnectionString` is empty and the source borrows an `NpgsqlDataSource` from DI, the option is ignored: the pool belongs to that registration, so set the name there (`AddNpgsqlDataSource(cs, b => b.ConnectionStringBuilder.ApplicationName = "…")`).

`CommandTimeout` is the per-command timeout in seconds — the string's `Command Timeout` keyword. `null` leaves the keyword (or the Npgsql default of 30 seconds) in place, `0` means no limit:

```csharp
o.CommandTimeout = 180;             // code
// { "Postgres": { "CommandTimeout": 180 } }  — configuration
```

It covers every command on the source; the connect/pool-wait timeout is still `Timeout` in the connection string (15 seconds by default). A negative value fails validation on the first resolve, and, like `ApplicationName`, the option does not apply to a borrowed `NpgsqlDataSource`.

### From a configuration section

```csharp
// appsettings.json:
// { "Postgres": { "ConnectionString": "Host=…;Database=…;Username=…;Password=…" } }
services.AddSaPostgreSqlDataSource(b => b.FromConfiguration("Postgres"));
```

The section binds in a fixed slot **first**, so an `Options(...)` `Configure` has the last word. The `Options(...)` actions replay after the registration's own `PostConfigure` and `Validate`, so your checks add to the built-in ones instead of replacing them.

### Reusing an existing NpgsqlDataSource

When `ConnectionString` is empty, the data source is built from an `NpgsqlDataSource` registered in DI — sharing its connection pool instead of opening a second one. The wrapper never disposes it; ownership stays with the registration:

```csharp
services.AddSingleton(new NpgsqlDataSource("Host=db;Database=mydb;Username=usr;Password=pwd"));
services.AddSaPostgreSqlDataSource();
```

On a keyed instance, an empty string likewise falls back to the `NpgsqlDataSource` registered with the same key.

### Multiple databases (keyed)

One container can hold several independent data sources — one per key. Each key gets its own named `PgDataSourceOptions` instance (its own connection string) and its own keyed `IPgDataSource`; resolve with `GetRequiredKeyedService<IPgDataSource>(key)`:

```csharp
services.AddSaPostgreSqlDataSource("orders", b => b
    .Options(ob => ob.Configure(o => o.ConnectionString = "Host=orders;Database=orders;Username=usr;Password=pwd")));
services.AddSaPostgreSqlDataSource("billing", b => b
    .Options(ob => ob.Configure(o => o.ConnectionString = "Host=billing;Database=billing;Username=usr;Password=pwd")));

// Usage:
var orders = serviceProvider.GetRequiredKeyedService<IPgDataSource>("orders");
var billing = serviceProvider.GetRequiredKeyedService<IPgDataSource>("billing");
```

Named options are read through `IOptionsMonitor<PgDataSourceOptions>.Get(key)`. The default data source (the `string.Empty` key, also what the keyless call registers) additionally gets an unnamed alias, so `GetRequiredService<IPgDataSource>()` and `GetRequiredKeyedService<IPgDataSource>(string.Empty)` return the same instance.

In 0.22 `PgDataSourceResolver` checks keyed `IPgDataSource` and `NpgsqlDataSource` first, then shared sources in the same order. `TryResolve` returns `false` for a missing source. Exceptions from registered factories propagate to the caller.

The `string.Empty` key is the original unnamed data source: the one-argument `AddSaPostgreSqlDataSource(configure)` delegates to `AddSaPostgreSqlDataSource(string.Empty, configure)`, so existing code is unchanged.

### Validation

The connection string is normalised (trimmed) in `PostConfigure` and then validated on the way out: a non-empty value must parse as a PostgreSQL connection string (checked with the same `NpgsqlConnectionStringBuilder` Npgsql uses, so a typo in `Host=` surfaces as an early `OptionsValidationException` rather than a bare `FormatException` from the middle of the first query); an empty value is only valid when an `NpgsqlDataSource` is registered in the collection.

`ValidateOnStart()` turns a bad configuration into an `OptionsValidationException` at host start, and the same check fires when `IOptions<PgDataSourceOptions>.Value` is first read — i.e. on the first data-source resolve — so even a bare `ServiceCollection` fails fast instead of deep in a query.

The validator is an explicit `IValidateOptions<PgDataSourceOptions>` rather than `ValidateDataAnnotations()`: the latter is marked `RequiresUnreferencedCode` (IL2026) and breaks Native AOT, which this assembly is built for.

Register the data source with configuration only once **per key** — a second *configuring* call (one carrying a `configure` callback — the section comes via `FromConfiguration`, the settings via `Options(...)`) for the same key throws `InvalidOperationException`, because both `Configure` callbacks would otherwise apply to the same options instance and the settings would silently merge. A call for a different key is always allowed — that is the point of keyed registration. Bare calls (no callback at all) may be repeated by design: `AddSaPartitional` and `AddSaOutboxUsingPostgreSql` each register a bare data source, and a single configuring call — wherever it sits — is the one that takes effect.
