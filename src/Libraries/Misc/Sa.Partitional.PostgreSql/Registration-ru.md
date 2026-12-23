# Подключение БД и изоляция модулей

[← Sa.Partitional.PostgreSql](Readme-ru.md) · [English](Registration.md)

## Регистрация модуля в 0.22

Вызывайте `AddSaPartitional` один раз для каждого ключа, включая модуль без ключа. Для расширения используйте `ConfigureSaPartitional`. Повторная регистрация и попытка настроить отсутствующий модуль вызывают `InvalidOperationException`.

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

Для именованного модуля DI сначала проверяет `IPgDataSource` и `NpgsqlDataSource` с его ключом, затем общие источники в том же порядке. Ошибки фабрики передаются вызывающему коду.

## Настройка — конвейер options

Три типа скалярных настроек — `PartitionCacheSettings`, `PartitionMigrationSettings`,
`PartitionCleanupSettings` — обслуживаются стандартным конвейером
`Microsoft.Extensions.Options`, по **одному именованному экземпляру на модуль** (имя — ключ модуля,
для keyless — безымянный экземпляр). Каждый метод `AddPart*` принимает один callback, собирающий
три вида намерений:

| Вызов | Назначение |
|-------|------------|
| `FromConfiguration(path)` | Привязать настройки к секции конфигурации, например `"Partitional:Cache"` или `"Partitional:outbox:Cache"` (побеждает последний вызов) |
| `Configure((sp, settings) => ...)` | Задать настройки кодом — тот же делегат `(IServiceProvider, TSettings)`, что и раньше |
| `Options(ob => ...)` | Запасной выход: «сырой» `OptionsBuilder<T>` (`Configure` / `PostConfigure` / `Validate`) |

Порядок конвейера фиксирован — **секция → код → действия `Options(...)` → валидация** — независимо
от того, как вызовы разложены по fluent-цепочке: конфигурация это база, код её перекрывает, а
`Options(...)` принимает окончательное решение.

```csharp
builder.Services.AddSaPartitional((sp, builder) => { /* объявления таблиц */ })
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

Keyed-модуль привязывается к своей секции — по одному именованному экземпляру на модуль, поэтому
модули изолированы:

```csharp
services.AddSaPartitional("outbox", ...)
    .AddPartCache(b => b.FromConfiguration("Partitional:outbox:Cache"));
```
