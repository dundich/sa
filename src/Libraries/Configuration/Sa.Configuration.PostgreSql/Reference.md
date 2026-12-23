# Table schema, options and loading order

[← Sa.Configuration.PostgreSql](Readme.md) · [Русский](Reference-ru.md)

## Details

### Options

| Option | Default | Meaning |
|--------|---------|---------|
| `MaxAttempts` | `3` | Total load attempts, including the first. `0` and `1` mean a single attempt |
| `MedianFirstRetryDelay` | `530` | Median first-retry delay in ms; every delay is jittered. The first retry is always immediate |
| `SkipEmptyValues` | `true` | Drop rows whose **value** is `NULL` or empty. See *Layers*. Empty **keys** are dropped regardless of this setting |
| `DoubleUnderscoreAsSeparator` | `false` | With `true`, read `__` in a key as the `:` separator, i.e. `sa__pg__host` ≡ `sa:pg:host` |
| `LastWins` | `true` | On duplicate keys the last row wins. `false` — the first one |

```csharp
builder.Configuration.AddSaPostgreSqlConfiguration(
    PgConfigurationConnection.ConnectionString("..."),
    new PostgreSqlConfigurationOptions
    {
        SelectSql = "SELECT key, value FROM app_settings",
        MaxAttempts = 5,
        MedianFirstRetryDelay = 200,
        SkipEmptyValues = false,
        DoubleUnderscoreAsSeparator = true,
        LastWins = true,
    });
```

Transient Npgsql errors (network failures, SQLSTATE `08xxx`) are retried with decorrelated jitter back-off. The connection pool is created once and reused by all `Reload()` calls rather than rebuilt on every load.

`ToString()` is overridden on both the options and the connection strategy: parameter values are counted but not printed, and the password in the connection string is masked. Both are therefore safe to interpolate into logs.

### Load behavior

| Situation | Result |
|-----------|--------|
| Key `NULL` | Skipped — always, regardless of `SkipEmptyValues` |
| Key empty or whitespace-only | Skipped — always, regardless of `SkipEmptyValues` |
| Value `NULL` in the database | Skipped by default — see *Layers* |
| Value is an empty or whitespace-only string | Skipped by default — see *Layers* |
| Leading/trailing whitespace in a key or value | Trimmed |
| Key contains `__` | Read as the `:` separator only with `DoubleUnderscoreAsSeparator = true` |
| Query returned fewer than 2 columns | `InvalidOperationException` naming the actual column count |
| Transient connection error | Retried up to `MaxAttempts` |
| Permanent query error | Fails on the first attempt |
| Error after all retries | `InvalidOperationException` with the original exception in `InnerException` |
| Load cancellation | `OperationCanceledException` — never wrapped |
| Duplicate keys in the result | The last row wins (`LastWins`) |

### Layers

`IConfiguration` takes a value from the highest-priority source that contains the key. With `SkipEmptyValues = true` (the default) a `NULL` or empty value in the database means the source simply does not contain that key, and a lower-priority source answers for it:

```csharp
builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
{
    ["feature_x"] = "fallback"
});
// in the database feature_x = ''  →  configuration["feature_x"] == "fallback"
```

Set `SkipEmptyValues = false` to keep those values and override everything below:

```csharp
// in the database feature_x = ''  →  configuration["feature_x"] == ""
```

A `NULL` value cannot override a lower-priority source, because `ConfigurationRoot` keeps walking providers while they return `null`. Only an empty string overrides.

### Table schema

The minimal table the provider needs:

```sql
CREATE TABLE app_settings (
    key   VARCHAR PRIMARY KEY,
    value TEXT
);

-- Sample data
INSERT INTO app_settings (key, value) VALUES
    ('theme',      'dark'),
    ('language',   'en'),
    ('debug_mode', '');   -- skipped by default: delegated to lower sources
```

`PRIMARY KEY` on `key` is optional — without it duplicates are resolved by `LastWins`.

### Dependencies

- `Microsoft.Extensions.Configuration`
- `Npgsql` (`NpgsqlParameter` is part of the public API)
- `Sa.Data.PostgreSql` (the Npgsql wrapper with `PgRetryStrategy` and `IPgDataSource`)
- `Sa.Configuration` (the dynamic-source marker, runtime/reloader and the client configuration registry)
