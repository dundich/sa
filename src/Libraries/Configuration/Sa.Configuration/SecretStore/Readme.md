# Secrets Class

[Русский](Readme-ru.md)

The `Secrets` class provides a unified way to manage and retrieve sensitive information, such as API keys, database passwords, and other configuration settings, from various sources. It is designed to facilitate secure access to secrets in your application, allowing you to easily populate placeholders in strings with the corresponding secret values.

## Configuration Loading Order

The default chain (`Secrets.CreateDefault()`) is resolved with LIFO priority — the last store wins:

| # | Source | Role |
|---|--------|------|
| 1 | `secrets.txt` | plaintext defaults |
| 2 | `secrets.{env}.txt` | plaintext per environment |
| 3 | `secrets.pub` | encrypted defaults |
| 4 | `secrets.{env}.pub` | encrypted per environment |
| 5 | `secrets.{client}.pub` | encrypted per client |
| 6 | `secrets.{client}.{env}.pub` | encrypted per client and environment |
| 7 | `.env` | local overrides; also holds the decryption key |
| 8 | `.env.{env}` | local per-environment overrides |
| 9 | Environment variables | override every file |
| 10 | Command-line arguments | highest priority |

`{env}` is the exact value of `Secrets.GetEnvironmentName()` (`DOTNET_ENVIRONMENT` → `ASPNETCORE_ENVIRONMENT` → `environment`, falling back to `Production`). To use short names such as `dev`, set `DOTNET_ENVIRONMENT=dev` — both plaintext and encrypted file names follow it.

File paths are resolved against the current working directory first and `AppContext.BaseDirectory` second.

### Example

secrets.txt
```
# Postgres

sa_pg_user=user
sa_pg_password=password
sa_pg_host=localhost
sa_pg_port=5432
sa_pg_database=postgres
sa_pg_schema=public

# ElasticSearch
sa_es_connection=http://login:password@localhost:9202
```

appsettings.json
```
{
    "pg": {
      "connection": "User ID={{sa_pg_user}};Password={{sa_pg_password}};Host={{sa_pg_host}};Port={{sa_pg_port}};Database={{sa_pg_database}};Pooling=true;SearchPath={{sa_pg_schema}};Command Timeout=180;"
    },
    "es": {
      "connection": "{{sa_es_connection}}"
    }
}
```

## Dynamic Resolution

Stores are checked first. When every store misses, the optional `Resolver` callback gets a last chance — this is where Vault, an HTTP call or a cache belongs:

```csharp
SecretOptions options = new()
{
    Resolution = new SecretResolutionOptions
    {
        Resolver = key => vault.TryGet(key, out string? value) ? value : null,
        OnUnresolvedSecret = miss => logger.LogWarning(
            "Secret {Key} was not resolved (optional: {Optional})", miss.Key, miss.IsOptional),
    },
};
```

Resolution order for one placeholder:

1. the store chain (LIFO — the last store wins);
2. `Resolution.Resolver`;
3. if the resolver returned `null`, the `?` marker in `{{?key}}` (or `returnNullIfSecretNotFound: true`) decides between `null` and an exception.

`OnUnresolvedSecret` fires only during placeholder substitution, after the resolver has missed and before the `null`/exception decision; it receives the key and whether the miss is optional, never the secret value.

> The configuration pipeline calls `PopulateSecrets(..., returnNullIfSecretNotFound: true)`, so an unresolved configuration placeholder becomes `null` and still reports through `OnUnresolvedSecret`. Direct calls are strict unless the placeholder is `{{?key}}` or the flag is set.

## Guides

- [Read and validate encrypted files](EncryptedFiles.md)
