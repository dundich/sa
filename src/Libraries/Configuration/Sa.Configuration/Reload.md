# Reload dynamic settings

[← Sa.Configuration](Readme.md) · [Русский](Reload-ru.md)

## Dynamic layer reload

`IConfigurationRoot.Reload()` re-reads **all** providers, files included. When only the database layer should be refreshed, use the runtime:

```csharp
ISaConfigurationReloader reloader = app.Services.GetRequiredService<ISaConfigurationReloader>();

await reloader.ReloadDynamicAsync(cancellationToken);
```

Dynamic providers are reloaded, the pass (placeholders, aliases, custom transforms) is recomputed from the fresh values, and reload tokens are raised. Static providers and their file watchers are untouched. A failed load keeps the previous snapshot: a temporary database problem never blanks a working configuration.

No background service is registered unless asked for:

```csharp
builder.Services.AddSaConfigurationRuntime(builder.Configuration);   // manual only
builder.Services.AddSaConfigurationRuntime(builder.Configuration, o =>
{
    o.InitialLoad = SaDynamicInitialLoad.Hosted;      // load before the server starts
    o.DynamicReload = true;                           // periodic polling
    o.DynamicReloadInterval = TimeSpan.FromSeconds(15);
});
```

All options and the late-binding (`FromServices`) behaviour — in [Dynamic reload: options](#dynamic-reload-options).

## Dynamic reload: options

| Option | Default | Meaning |
|--------|---------|---------|
| `InitialLoad` | `Explicit` | `Explicit` — nothing happens until you call `EnsureInitializedAsync`; `Hosted` — a one-shot hook loads before the first request and fails the startup on error; `Background` — the host starts immediately and the error is logged |
| `DynamicReload` | `false` | registers exactly one hosted service with a `PeriodicTimer`; without it there is no timer |
| `DynamicReloadInterval` | 30 s | polling period |
| `DynamicReloadInitialDelay` | `null` | delay before the first poll (one interval by default) |

Late binding (`PgConfigurationConnection.FromServices()`) resolves from the container during `EnsureInitializedAsync`, i.e. after `builder.Build()`; with an explicit `DataSource`/`ConnectionString` the init step is not needed. Initialization is idempotent; a failed periodic reload is just logged, and the previous snapshot stays in force.
