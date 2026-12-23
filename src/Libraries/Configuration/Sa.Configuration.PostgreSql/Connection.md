# Choose a connection and query

[← Sa.Configuration.PostgreSql](Readme.md) · [Русский](Connection-ru.md)

## Connection strategies

`PgConfigurationConnection` has three shapes — the same "where does the data come from" question the rest of `Sa.Data.PostgreSql` answers:

| Strategy | Ownership | When the connection is available |
|----------|-----------|----------------------------------|
| `ConnectionString("…")` | the source creates and disposes its own pool | immediately, at registration |
| `DataSource(IPgDataSource)` | the caller owns it | immediately, at registration |
| `FromServices("key"?)` — **the default** | the application pool (`PgDataSourceResolver`: keyed `IPgDataSource` → plain `IPgDataSource` → `NpgsqlDataSource`) | from the first runtime initialization |

A shared application pool:

```csharp
IPgDataSource appDataSource = IPgDataSource.Create(connectionString);

builder.Configuration.AddSaPostgreSqlConfiguration(
    appDataSource,
    new PostgreSqlConfigurationOptions { SelectSql = "SELECT key, value FROM app_settings" });
```

Or let the source take the registered one — nothing is created and nothing is disposed:

```csharp
builder.Services.AddSaPostgreSqlDataSource(b => b.FromConfiguration("Postgres"));

builder.Configuration.AddSaPostgreSqlConfiguration(
    new PostgreSqlConfigurationOptions { SelectSql = "SELECT key, value FROM app_settings" });

builder.Services.AddSaConfigurationRuntime(builder.Configuration);

var app = builder.Build();
await app.Services.GetRequiredService<ISaConfigurationReloader>()
    .EnsureInitializedAsync(app.Lifetime.ApplicationStopping);
```

`FromServices` is **late binding**: configuration is assembled before the container exists, so the source resolves on the first runtime initialization. Until then the database layer serves no keys, which means such a source must be initialized before the first request (explicitly, or with the host hook — see `SaDynamicInitialLoad`). If values are needed while the `IServiceCollection` is still being built, use `ConnectionString`/`DataSource`. `AsOptional()` turns an unresolvable source into an empty layer instead of a failed startup.

## Parameterized queries

Use `@parameters` to filter settings by client or tenant:

```csharp
builder.Configuration.AddSaPostgreSqlConfiguration(connectionString, new PostgreSqlConfigurationOptions
{
    SelectSql = "SELECT key, value FROM client_settings WHERE client_id = @client_id",
    Parameters = [new NpgsqlParameter("client_id", "acme-corp")]
});
```

Columns are read by position: the query must return **exactly two** columns, `(key, value)`. Anything else is a startup error, including the three-column `(client, key, value)` shape: read as `(key, value)` one column would silently shift into another. Parameters are cloned on every load, so a single options instance can be reused.
