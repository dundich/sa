# Choose sources and set precedence

[← Sa.Configuration](Readme.md) · [Русский](Sources-ru.md)

## How the configuration is built

Sources fall into two layers:

| Layer | What it is | How it changes at runtime |
|-------|------------|---------------------------|
| **Static** | `appsettings.json`, `appsettings.{env}.json`, environment variables, arguments, `secrets*.txt` | file edit, `IConfigurationRoot.Reload()`, or a restart |
| **Dynamic** | PostgreSQL or any other `ISaDynamicConfigurationSource` | `ISaConfigurationReloader.ReloadDynamic[Async]()` — **only** this layer is re-read |

One rule: **a source added later overrides the earlier one**. The secrets/alias pass always runs after the sources, so it sees the assembled configuration.

```csharp
builder.Configuration.AddSaConfiguration(sa =>
{
    sa.UseStandardSources();   // appsettings.json → appsettings.{env}.json → env → args
    sa.UseSecrets();           // {{…}} and key aliases

    // Optional: the dynamic layer overrides the static one.
    sa.UseDynamic(new DatabaseConfigurationSource(
        new PostgreSqlConfigurationOptions { SelectSql = "SELECT key, value FROM setting" },
        PgConfigurationConnection.FromServices()));
});
```

`UseStandardSources()` is idempotent: ASP.NET Core and the generic host already add those sources, so the method does nothing. The other builder methods are in [Builder: methods and order](#builder-methods-and-order).

## Command-line arguments

```csharp
using Sa.Configuration.CommandLine;

// some.exe --config_db /share/data.db --debug --port -5
var args = new Arguments(args);

string? configDb  = args["config_db"];       // → "/share/data.db"
bool?   debug     = args.GetBool("debug");   // → true
int?    port      = args.GetInt("port");     // → -5
TimeSpan? timeout = args.GetTimeSpan("timeout");
```

Supported: `--key value`, `--key=value`, `-key value`, `-key=value` and the boolean `-flag`; negative numbers are treated as values. A double underscore in a name is how you spell `:`: `--sa__pg__host` is read as `sa:pg:host`.

Full format coverage, typed getters and edge cases — in [CommandLine/Readme.md](CommandLine/Readme.md).

## Alongside Sa.Configuration.PostgreSql

The PostgreSQL package adds a dynamic source and places the secrets pass after it:

```csharp
using Sa.Configuration.PostgreSql;

// The app pool (or an NpgsqlDataSource): nothing extra is created.
builder.Configuration.AddSaPostgreSqlConfiguration(
    new PostgreSqlConfigurationOptions { SelectSql = "SELECT key, value FROM app_settings" });

// Or an explicit pool, or a connection string owned by the source itself:
builder.Configuration.AddSaPostgreSqlConfiguration(
    appDataSource, new PostgreSqlConfigurationOptions { SelectSql = "SELECT key, value FROM app_settings" });
builder.Configuration.AddSaPostgreSqlConfiguration(
    "Host=db;Database=app;Username=app;Password=…",
    new PostgreSqlConfigurationOptions { SelectSql = "SELECT key, value FROM app_settings" });
```

The database layer is registered after the static sources, so it overrides them; aliases apply on top of the database values. Query shapes and reload details — in [the package README](../Sa.Configuration.PostgreSql/Readme.md).

## Builder: methods and order

| Method | What it adds |
|--------|--------------|
| `UseStandardSources(...)` | `appsettings.json`, `appsettings.{env}.json`, environment variables, arguments. **Idempotent**: in ASP.NET Core / the generic host the host already added them, so the method does nothing |
| `UseSecrets(...)` | the existing secrets pipeline: placeholders, aliases, the arguments source |
| `UseDynamic(source)` | a source whose values change at runtime; placed after the static ones |
| `Use(source)` | any `IConfigurationSource` — for sources without a dedicated method |
| `Finalize()` | moves the pass to the end; needed only when sources are added directly to `sa.Builder` |

A source registered after the last Sa call is a normal provider and overrides the pass for its keys. `Finalize()` (or `sa.Builder.Add(...)`, then `Finalize()`) is the explicit way to restore the order.
