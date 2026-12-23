# Configure client overrides

[← Sa.Configuration](Readme.md) · [Русский](Clients-ru.md)

## Clients: core and overlays

The core holds the shared values. A client has **its own root** with **the same key names**, laid over the shared ones: reading takes the client value first and falls back to the core.

```text
core ("s3_url" = "A")                     ← shared value
client1 ("s3_url" = "B1")                 ← separate root, same key name
client2 ("s3_url" = "C")                  ← separate root, same key name

cf["s3_url"]                             → "A"
clients.GetClient("client1")["s3_url"]   → "B1"
clients.GetClient("client2")["s3_url"]   → "C"
```

There is no `sa:clients:{client}:{key}` prefix: the roots are independent, so one client's values cannot leak into the core or into another client. A client exists as soon as a provider has returned at least one row for it.

The canonical shape is two tables: shared values in `setting`, overrides in `client_settings` keyed by `client_id`.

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

A provider is a callback that returns flat rows `(client_id, key, value)` for **all** clients at once; the registry does the grouping. The callback's dependencies (up to three plus a `CancellationToken`) come from DI:

```csharp
using Sa.Configuration.Clients;

builder.Services.AddSingleton<IClientSettingsStore, PgClientSettingsStore>();

builder.Services.AddSaClientConfigurations(builder.Configuration, clients =>
{
    clients.Add<IClientSettingsStore>(
        (store, cancellationToken) => store.LoadAllAsync(cancellationToken));
});
```

When the clients live in the static configuration, no database is needed:

```json
{
  "s3_url": "A",
  "theme": "dark",

  "clients": {
    "acme": { "s3_url": "B1", "theme": "light" },
    "beta": { "s3_url": "C", "language": "de" }
  }
}
```

```csharp
builder.Services.AddSaClientConfigurations(builder.Configuration, clients =>
    clients.UseConfiguration(builder.Configuration));
```

Reading:

```csharp
public sealed class SettingsEndpoints(IConfiguration core, IClientConfigurations clients)
{
    public string CoreS3Url => core["s3_url"]!;                              // "A"
    public string Client1S3Url => clients.GetClient("client1")["s3_url"]!;   // "B1"
    public string Client2S3Url => clients.GetClient("client2")["s3_url"]!;   // "C"
    public IReadOnlyCollection<string> Known => clients.Clients;             // ["client1", "client2"]
}
```

An unknown client sees only the core; `TryGet` never throws, even with `ThrowForUnknownClient`. Providers are called lazily and again on `ReloadDynamicAsync()`, so a new client appears without a restart.

Overlay rules, keyed injection (`[FromKeyedServices("acme")] IConfiguration`), and attaching/removing clients at runtime — in [Clients: full rules](#clients-full-rules).

## Clients: full rules

**Providers.** The `clients.Add<T1[,T2[,T3]]>(...)` callback receives one to three services from the container plus a `CancellationToken` and returns `(client_id, key, value)` rows for all clients at once. The provider knows nothing about roots, splitters or prefixes.

| Shape | When to use |
|---|---|
| `clients.Add<T1>((t1, ct) => rows)` | the provider needs one DI service |
| `clients.Add<T1, T2>((t1, t2, ct) => rows)` | two services (say, a store and a logger) |
| `clients.Add<T1, T2, T3>((t1, t2, t3, ct) => rows)` | three services |
| `clients.UseConfiguration(configuration)` | clients and values live in a configuration section, no database needed |
| `AttachAsync(client, source)` | a client appears at runtime |
| `clients.Configure(o => …)` | tune `ThrowForUnknownClient` / `EagerLoad` |

Several providers can be registered — their rows are merged per client, and on a key collision the later row wins:

```csharp
builder.Services.AddSaClientConfigurations(builder.Configuration, clients =>
{
    clients.Add<IClientSettingsStore>((store, ct) => store.LoadAllAsync(ct));

    clients.Add<IDefaultsStore, ILogger<Clients>>(
        (defaults, logger, ct) => defaults.LoadAsync(logger, ct));
});
```

**Clients from a section.** `UseConfiguration` registers the same kind of provider over a section: child elements are client ids, keys inside are named like the core ones and are read **without** the section prefix. A different layout changes only the path:

```csharp
clients.UseConfiguration(builder.Configuration, new ConfigurationClientSourceOptions
{
    SectionPath = "tenants",        // tenants:acme:s3_url, tenants:beta:s3_url, …
});
```

**Reading rules.**

- a client value beats the core value for the same key; when the client has none, the core value is used;
- a client sees only its own root plus the core — never another client's values; the clients section of the section provider is hidden from every view;
- an empty string is dropped when rows are read and falls back to the core value — `ClientConfigurationOptions.SkipEmptyValues` (on by default); `false` makes an empty string an explicit client value; an empty value produced by a transform stays local to the client;
- an unknown client reads core values; `TryGet` reports whether it is known and never throws, even with `ThrowForUnknownClient` (only `GetClient` throws);
- `Clients` is the union of ids returned by providers and clients attached at runtime;
- client rows go through the same pass as the core: placeholders are substituted and aliases expand inside the client's own rows (the alias source is looked up in the client first, then in the core). A derived value that merely repeats the core is not copied into the overlay — the client reads the core live; an unresolved placeholder reads as an empty string on the client. The exception is the section provider: the core pass nulls an unresolved placeholder **before** the section is read, so the client takes the core value;
- keys use the canonical `:` form: `sa__pg__host` is the same setting as `sa:pg:host`.

Sections work over both roots:

```csharp
IConfiguration db = clients.GetClient("client1").GetSection("db");
db["host"]; // the client1 value if present, otherwise the core value
```

**Aliases and placeholders inside a client overlay** work like the core:

```text
core:    auth_base_url = https://core.example.com   → sa:scope:api:auth:base_url = https://core.example.com
client1: auth_base_url = https://acme.example.com   → sa:scope:api:auth:base_url = https://acme.example.com
client2: (no such row)                              → https://core.example.com, read live from the core

client1: api_token = {{acme_token}}                 → the substituted secret, never a literal
```

**Keyed injection.** When the client id is known at compile time, its root is resolved by key:

```csharp
using Microsoft.Extensions.DependencyInjection;   // [FromKeyedServices]

public static class Clients
{
    public const string Acme = "acme";
    public const string Beta = "beta";
}

builder.Services.AddSaClientConfigurations(builder.Configuration, clients =>
    clients.UseConfiguration(builder.Configuration));

// Minimal API: the known client comes from the container.
app.MapGet("/acme/settings", ([FromKeyedServices(Clients.Acme)] IConfiguration acme) => new
{
    S3Url = acme["s3_url"],        // "B1"
    Theme = acme["theme"],         // "light"
    Language = acme["language"],   // "en" — core fallback
});

// A regular service: the same keyed injection in the constructor.
public sealed class AcmeStorage([FromKeyedServices(Clients.Acme)] IConfiguration configuration)
{
    public string S3Url => configuration["s3_url"]!;
}

// Code that has an IServiceProvider:
IConfiguration beta = app.Services.GetRequiredKeyedService<IConfiguration>(Clients.Beta);
beta["s3_url"];                    // "C"
```

The key is the client id from `client_settings.client_id` (or a child key of the section), compared case-insensitively. Injection happens on every resolve, so a client added or updated later is visible on the next request without re-registration. The keyed registration uses `KeyedService.AnyKey`, so a name known only at runtime works too. Enumerating keyed services does not enumerate clients — use `IClientConfigurations.Clients` for that.

A name known only at runtime is passed to the registry:

```csharp
app.MapGet("/settings/{client}", (string client, IClientConfigurations clients) =>
    new { Client = client, S3Url = clients.GetClient(client)["s3_url"] });
```

**Attaching and removing at runtime.**

```csharp
await clients.AttachAsync("acme", new MemoryConfigurationSource
{
    InitialData = new Dictionary<string, string?> { ["s3_url"] = "B1" },
});

await clients.RemoveAsync("acme");   // the view falls back to core values again
```

`AttachAsync` replaces an existing overlay for the same client and disposes the replaced one. `RemoveAsync` returns `false` and changes nothing for a client a provider still returns: its overlay would be rebuilt on the next access anyway. Only an attachment added at runtime can be removed. A runtime attachment is used as-is: the transform chain runs over overlays built from provider rows, not over an attached `IConfigurationSource`.

Views returned by `GetClient` are live: on each access they ask the registry for the current root, so attach/remove/reload is visible through a reference obtained earlier. `GetReloadToken()` on such a view composes the core, the overlay and the registry, so the callback fires on attach/remove as well. The registry is thread-safe.
