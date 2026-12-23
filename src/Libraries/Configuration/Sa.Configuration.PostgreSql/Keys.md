# Map keys and aliases

[← Sa.Configuration.PostgreSql](Readme.md) · [Русский](Keys-ru.md)

## Keys and separators

The configuration separator is `:`, so a nested setting is read as `configuration["sa:pg:host"]`.

By default the source stores keys **as-is** and reformats nothing. If the database is populated from the same places as environment variables (where the separator is `__`), enable the environment convention:

```csharp
var options = new PostgreSqlConfigurationOptions
    {
        SelectSql = "SELECT key, value FROM app_settings",
    DoubleUnderscoreAsSeparator = true,
};
```

```sql
INSERT INTO app_settings (key, value) VALUES
    ('sa__pg__host', 'db.internal'),   -- read as sa:pg:host
    ('sa:pg:port',   '5432');          -- read as sa:pg:port
```

The alias works in both directions: keys are stored in canonical form with `:`, but `configuration["sa__pg__host"]` also responds. A single underscore is data, not a separator (`config_db` remains `config_db`). Replacement is pairwise, like in `AddEnvironmentVariables()`: `a____b` becomes `a::b`.

After normalization two keys may mean one setting. If the query returns both records for the same path, they are duplicates, and `LastWins` decides which value survives.

## Key aliases

This package itself does not map keys. Explicit aliases — the link "C# path `sa:scope:api:auth:base_url` ← flat `auth_base_url`" — live in the Secrets layer of **[Sa.Configuration](../Sa.Configuration)** and apply to the aggregate configuration of **all** providers:

```csharp
using Sa.Configuration;

builder.Configuration.AddSaConfiguration(new SecretOptions
{
    KeyAliases = new KeyAliasOptions
    {
        KeyAliases =
        {
            ["sa:scope:api:auth:base_url"] = "auth_base_url",
            ["sa:scope:api:auth:token_ttl"] = "auth_token_ttl",
        },
    },
});
```

If this PostgreSQL source is registered **after** the alias pass and stores canonical paths itself, finalize the pipeline so the aliases are laid over it:

```csharp
builder.Configuration
    .AddSaPostgreSqlConfiguration(...)
    .AddSaConfiguration(...)
    .FinalizeSaConfiguration();
```

Full alias behaviour — in [Sa.Configuration](../Sa.Configuration/Keys.md#aliases-full-rules).
