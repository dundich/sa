# Sa.Configuration.PostgreSql

[Русский](Readme-ru.md)

A configuration source that reads settings from a PostgreSQL table. Values can be changed right in the database, and the application picks them up via `ReloadDynamicAsync()` — no redeploy, no restart.

The package complements **[Sa.Configuration](../Sa.Configuration)**: secrets in placeholders, key aliases and per-client overlays come from the base package; this one adds the data source and its options.

Prepare a query that returns two columns, key and value. Give the app read access. Verify one key before configuring reloads.

## Installation

```bash
dotnet add package Sa.Configuration.PostgreSql
```

## Quick start

```csharp
using Sa.Configuration.PostgreSql;

var builder = WebApplication.CreateBuilder(args);

// The connection strategy says where the data comes from; the options say what to read.
builder.Configuration.AddSaPostgreSqlConfiguration(
    PgConfigurationConnection.ConnectionString("Host=localhost;Database=myapp;Username=app;Password=secret"),
    new PostgreSqlConfigurationOptions { SelectSql = "SELECT key, value FROM app_settings" });

var app = builder.Build();

// Reading settings
var theme = app.Configuration["theme"];          // → "dark"
var lang  = app.Configuration["language"];       // → "en"
```

The short form `AddSaPostgreSqlConfiguration(options)` uses `PgConfigurationConnection.FromServices()`: the application's already registered `IPgDataSource` (or `NpgsqlDataSource`) is reused, so no second pool is created.

Options are validated when the source is registered, so a blank query fails during host build rather than on the first load. The connection is validated by its own strategy (`ConnectionString(...)` parses it eagerly, `DataSource(...)` rejects `null`).

## Guides

[Browse the guides on GitHub](https://github.com/dundich/Sa/tree/main/src/Libraries/Configuration/Sa.Configuration.PostgreSql)

- [Choose a connection and query](Connection.md)
- [Map keys and aliases](Keys.md)
- [Override settings per client and reload](Clients.md)
- [Table schema, options and loading order](Reference.md)

## License

MIT
