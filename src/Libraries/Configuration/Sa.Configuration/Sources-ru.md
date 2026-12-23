# Источники и приоритет значений

[← Sa.Configuration](Readme-ru.md) · [English](Sources.md)

## Как устроена конфигурация

Источники делятся на два слоя:

| Слой | Что это | Как обновляется в рантайме |
|------|---------|----------------------------|
| **Static** | `appsettings.json`, `appsettings.{env}.json`, переменные окружения, аргументы, `secrets*.txt` | правка файла, `IConfigurationRoot.Reload()` или рестарт |
| **Dynamic** | PostgreSQL и любой другой `ISaDynamicConfigurationSource` | `ISaConfigurationReloader.ReloadDynamic[Async]()` — перечитывается **только** этот слой |

Правило одно: **источник, добавленный позже, перекрывает предыдущий**. Проход секретов и алиасов всегда выполняется после источников, поэтому видит уже собранную конфигурацию.

```csharp
builder.Configuration.AddSaConfiguration(sa =>
{
    sa.UseStandardSources();   // appsettings.json → appsettings.{env}.json → env → args
    sa.UseSecrets();           // {{…}} и алиасы ключей

    // Необязательно: динамический слой перекрывает статику.
    sa.UseDynamic(new DatabaseConfigurationSource(
        new PostgreSqlConfigurationOptions { SelectSql = "SELECT key, value FROM setting" },
        PgConfigurationConnection.FromServices()));
});
```

`UseStandardSources()` идемпотентен: в ASP.NET Core и generic host эти источники уже добавлены, и метод ничего не делает. Остальные методы builder'а — в разделе [Builder: методы и порядок](#builder-методы-и-порядок).

## Аргументы командной строки

```csharp
using Sa.Configuration.CommandLine;

// some.exe --config_db /share/data.db --debug --port -5
var args = new Arguments(args);

string? configDb  = args["config_db"];       // → "/share/data.db"
bool?   debug     = args.GetBool("debug");   // → true
int?    port      = args.GetInt("port");     // → -5
TimeSpan? timeout = args.GetTimeSpan("timeout");
```

Поддерживаются `--key value`, `--key=value`, `-key value`, `-key=value` и булев `-flag`; отрицательные числа считаются значениями. Двойное подчёркивание в имени — способ записать `:`: `--sa__pg__host` читается как `sa:pg:host`.

Полный разбор форматов, типизированные геттеры и краевые случаи — в [CommandLine/Readme-ru.md](CommandLine/Readme-ru.md).

## Вместе с Sa.Configuration.PostgreSql

Пакет PostgreSQL добавляет динамический источник и сам ставит проход секретов после него:

```csharp
using Sa.Configuration.PostgreSql;

// Пул приложения (или NpgsqlDataSource): ничего лишнего не создаётся.
builder.Configuration.AddSaPostgreSqlConfiguration(
    new PostgreSqlConfigurationOptions { SelectSql = "SELECT key, value FROM app_settings" });

// Либо явный пул, либо строка подключения, которой владеет сам источник:
builder.Configuration.AddSaPostgreSqlConfiguration(
    appDataSource, new PostgreSqlConfigurationOptions { SelectSql = "SELECT key, value FROM app_settings" });
builder.Configuration.AddSaPostgreSqlConfiguration(
    "Host=db;Database=app;Username=app;Password=…",
    new PostgreSqlConfigurationOptions { SelectSql = "SELECT key, value FROM app_settings" });
```

Слой БД зарегистрирован позже статики, поэтому перекрывает её; алиасы применяются поверх значений из БД. Формы запросов и детали обновления — в [README пакета](../Sa.Configuration.PostgreSql/Readme-ru.md).

## Builder: методы и порядок

| Метод | Что добавляет |
|-------|---------------|
| `UseStandardSources(...)` | `appsettings.json`, `appsettings.{env}.json`, переменные окружения, аргументы. **Идемпотентен**: в ASP.NET Core / generic host хост уже добавил их, и метод ничего не делает |
| `UseSecrets(...)` | прежний конвейер секретов: плейсхолдеры, алиасы, источник аргументов |
| `UseDynamic(source)` | источник, значения которого меняются в рантайме; ставится после статических |
| `Use(source)` | любой `IConfigurationSource` — для источников без отдельного метода |
| `Finalize()` | переносит проход в конец; нужно, только если источники добавляются напрямую в `sa.Builder` |

Источник, зарегистрированный после последнего вызова Sa, — обычный провайдер и выигрывает у прохода для своих ключей. `Finalize()` (или `sa.Builder.Add(...)`, затем `Finalize()`) — явный способ вернуть порядок.
