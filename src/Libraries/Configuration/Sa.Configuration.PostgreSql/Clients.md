# Override settings per client and reload

[← Sa.Configuration.PostgreSql](Readme.md) · [Русский](Clients-ru.md)

## Clients

The core reads the shared values; each client reads its overrides from a similar table filtered by `client_id`. Key names in both tables are **the same** — no prefix, no shared dictionary — so one client's values cannot leak into the core or into another client.

```sql
CREATE TABLE setting (
    key   TEXT PRIMARY KEY,
    value TEXT NOT NULL
);

INSERT INTO setting (key, value) VALUES
    ('s3_url',   'A'),
    ('theme',    'dark'),
    ('language', 'en');

CREATE TABLE client_settings (
    client_id TEXT NOT NULL,
    key       TEXT NOT NULL,
    value     TEXT NOT NULL,
    PRIMARY KEY (client_id, key)
);

INSERT INTO client_settings (client_id, key, value) VALUES
    ('client1', 's3_url', 'B1'),
    ('client1', 'theme',  'light'),
    ('client2', 's3_url', 'C'),
    ('client2', 'language', 'de');
```

The core is an ordinary two-column query:

```csharp
builder.Configuration.AddSaPostgreSqlConfiguration(
    PgConfigurationConnection.FromServices(),
    new PostgreSqlConfigurationOptions { SelectSql = "SELECT key, value FROM setting" });
```

The client layer is one query returning `(client_id, key, value)` for **all** clients at once; the registry groups rows by `client_id` and builds a root per client. There is no discovery step and no per-client query.

```csharp
using Sa.Configuration.Clients;
using Sa.Data.PostgreSql;

public sealed class PgClientSettingsStore(IPgDataSource dataSource)
{
    public async ValueTask<IReadOnlyList<ClientSetting>> LoadAllAsync(CancellationToken ct)
    {
        List<ClientSetting> rows = [];

        await dataSource.ExecuteReaderAsync(
            "SELECT client_id, key, value FROM client_settings",
            (reader, _) => rows.Add(new ClientSetting(
                reader.GetString(0), reader.GetString(1), reader.GetString(2))),
            initCommand: null,
            ct);

        return rows;
    }
}

builder.Services.AddSingleton<PgClientSettingsStore>();

builder.Services.AddSaClientConfigurations(builder.Configuration, clients =>
{
    // One dependency from DI (plus the token) → rows for all clients.
    clients.Add<PgClientSettingsStore>((store, ct) => store.LoadAllAsync(ct));
});
```

```csharp
IConfiguration core = app.Configuration;

core["s3_url"];                                       // "A"
clients.GetClient("client1")["s3_url"];               // "B1"
clients.GetClient("client2")["s3_url"];               // "C"
clients.GetClient("client1")["language"];             // "en" — core fallback
clients.Clients;                                      // ["client1", "client2"]
```

The store is called lazily on the first access and again on every `ReloadDynamicAsync()`, so a row inserted into `client_settings` appears without a restart. A separate pool or another database is just a different data source that the store resolves.

Overlay rules, keyed injection and attaching/removing clients at runtime — in [Sa.Configuration](../Sa.Configuration/Clients.md#clients-full-rules).

## Live configuration updates

When rows in the table change, the application picks up the new values like this:

```csharp
// Refresh only the database layer — files on disk are not re-read, while aliases/placeholders
// are recomputed from the fresh values:
await app.Services.GetRequiredService<ISaConfigurationReloader>()
    .ReloadDynamicAsync(cancellationToken);

// Full reload (all providers, files included):
((IConfigurationRoot)app.Configuration).Reload();
```

Periodic polling is opt-in and registers exactly one hosted service:

```csharp
builder.Services.AddSaConfigurationRuntime(builder.Configuration, o =>
{
    o.DynamicReload = true;
    o.DynamicReloadInterval = TimeSpan.FromSeconds(15);
});
```

`Reload()` replaces the whole key set: rows deleted from the database disappear, new ones appear. A **failed** load keeps the previous snapshot — a temporary database problem never blanks a working configuration.

`LoadAsync` is the asynchronous counterpart of `Load()`. It additionally raises the provider's reload token, so consumers that hold the provider itself (rather than an `IConfigurationRoot`) see the new snapshot. Concurrent reloads collapse into a single query.
