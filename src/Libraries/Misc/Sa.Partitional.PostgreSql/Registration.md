# Connect a database and isolate modules

[← Sa.Partitional.PostgreSql](Readme.md) · [Русский](Registration-ru.md)

## Module registration in 0.22

Call `AddSaPartitional` once per key, including the default module. Use `ConfigureSaPartitional` to extend it. Duplicate registration and configuring a missing module throw `InvalidOperationException`.

```csharp
services.AddSaPartitional("sales", pg => pg
    .WithConnectionString(connectionString)
    .WithCache(c => c.MaxEnsuredEntries = 4096)
    .WithMigration(m => { m.AsBackgroundJob = true; m.ForwardDays = 3; })
    .WithCleanup(c =>
    {
        c.AsBackgroundJob = true;
        c.DropPartsAfterRetention = TimeSpan.FromDays(30);
        c.CleanupMode = PartCleanupMode.Archive;
        c.ArchiveSchemaName = "archive";
    })
    .WithTables((_, tables) => tables.AddSchema(schema =>
        schema.AddTable("orders", "id bigint NOT NULL").PartByRange(PgPartBy.Day))));

services.ConfigureSaPartitional("sales", pg => pg.WithCache(c => c.CacheTtl = TimeSpan.FromMinutes(5)));
```

Named modules look up keyed `IPgDataSource` and `NpgsqlDataSource` first, then shared sources in the same order. Factory errors propagate to the caller.

## Configuration — the Options Pipeline

The three scalar settings types — `PartitionCacheSettings`, `PartitionMigrationSettings`,
`PartitionCleanupSettings` — are served by the standard `Microsoft.Extensions.Options`
pipeline, one **named instance per module** (the module key, or the unnamed instance for the
keyless module). Each `AddPart*` method takes one callback that collects three kinds of intent:

| Call | Purpose |
|------|---------|
| `FromConfiguration(path)` | Bind the settings from a configuration section, e.g. `"Partitional:Cache"` or `"Partitional:outbox:Cache"` (last call wins) |
| `Configure((sp, settings) => ...)` | Apply code settings — the same `(IServiceProvider, TSettings)` delegate as before |
| `Options(ob => ...)` | Escape hatch: the raw `OptionsBuilder<T>` (`Configure` / `PostConfigure` / `Validate`) |

The pipeline order is fixed — **section → code → `Options(...)` actions → validation** — no matter
how the calls are split across the fluent chain: configuration is the baseline, code wins over it,
and `Options(...)` has the final word.

```csharp
builder.Services.AddSaPartitional((sp, builder) => { /* table declarations */ })
    .AddPartCache(b => b
        .FromConfiguration("Partitional:Cache")
        .Configure((_, s) => s.CacheTtl = TimeSpan.FromMinutes(10)))
    .AddPartMigrationSchedule(b => b
        .FromConfiguration("Partitional:Migration")
        .Configure((_, s) => s.AsBackgroundJob = true))
    .AddPartCleanupSchedule(b => b.FromConfiguration("Partitional:Cleanup"));
```

```json
{
  "Partitional": {
    "Cache":     { "CacheTtl": "00:10:00", "CachedFromDate": "1.00:00:00" },
    "Migration": { "ForwardDays": 3, "AsBackgroundJob": true, "ExecutionInterval": "02:00:00" },
    "Cleanup":   { "DropPartsAfterRetention": "14.00:00:00", "InitialDelay": "00:05:00" }
  }
}
```

A keyed module binds its own section — one named instance per module keeps the modules isolated:

```csharp
services.AddSaPartitional("outbox", ...)
    .AddPartCache(b => b.FromConfiguration("Partitional:outbox:Cache"));
```
