# Configuration.Web

[Русский](Readme-ru.md)

ASP.NET Core Minimal API sample demonstrating **Sa.Configuration** — CLI argument parsing, secure secrets management from files/environment variables with `{{placeholder}}` substitution, and dynamic PostgreSQL-backed configuration.

## Quick Start

```bash
# 1. Start PostgreSQL (or use the shared Samples docker-compose)
cd src/Samples
docker compose up db -d

# 2. Run the sample
dotnet run --project Configuration.Web
```

Open `http://localhost:5245/settings` in your browser to see all configuration values loaded from three sources: CLI arguments, secrets file, and PostgreSQL database.

## What This Sample Demonstrates

1. **Secrets Management** — `{{sa_secret}}` placeholders in `appsettings.json` are resolved from a chain of stores: CLI arguments → environment variables → `.env` → encrypted files → plaintext files. This sample commits an AES-256-GCM-encrypted `secrets.lsr.Development.pub`.
2. **Dynamic Configuration from PostgreSQL** — Application settings live in a DB table and are reflected in-app without a restart; `POST /settings/reload` refreshes only that layer.
3. **Per-client configuration** — the shared values live in `setting`, each client's overrides live in `client_settings` split by `client_id`; `GET /settings/{client}` lays them over the core values, and no background service is registered. A known client can also be injected by key (`GET /settings/acme`).
4. **CLI Argument Parsing** — The `Arguments` class is wired through `AddSaConfiguration()` for command-line secret overrides.
5. **Zero ORM** — No EF Core or migrations. Just raw Npgsql with `CREATE TABLE IF NOT EXISTS`.

## Dependencies

| Package | Purpose |
|---------|---------|
| `Sa.Configuration` | Layer builder, secrets management, per-client configuration, dynamic reload |
| `Sa.Configuration.PostgreSql` | Dynamic config from PostgreSQL, including per-client rows |
| `Sa.Data.PostgreSql` | Npgsql client wrapper |
| `Npgsql` | `NpgsqlConnectionStringBuilder` for masking the password; arrives transitively, but the sample uses it directly |
| `Microsoft.AspNetCore.OpenApi` | OpenAPI support (dev only) |

## Guides

- [Configure the source chain](Sources.md)
- [Endpoint code and responses](Endpoints.md)

## License

MIT
