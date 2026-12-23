# Web configuration and dynamic settings

[← Samples Quick Start](README.md) · [Русский](Configuration-ru.md)

## 1. Configuration.Web

Demonstrates reading configuration from command-line arguments and a PostgreSQL `settings` table, served as a minimal ASP.NET Core API.

### What it does

1. Creates a slim ASP.NET app.
2. Parses CLI args via `Sa.Configuration.Arguments`.
3. Reads secrets (e.g. connection strings) from env vars / files.
4. Seeds a `settings` table in PostgreSQL.
5. Hot-reloads settings from DB — changes reflect without restart.
6. Exposes `GET /settings` returning all config keys.

### Run

```powershell
# 1. Ensure PostgreSQL is running
docker compose up -d db

# 2. Set the connection string (or pass as CLI arg)
$env:sa__pg__connection = "Host=localhost;Username=postgres;Password=postgres;Database=postgres"

# 3. Run
dotnet run --project Configuration.Web
```

### Test

```powershell
curl http://localhost:5000/settings
```

Expected response:

```json
[
  { "key": "sa:pg:connection", "value": "Host=localhost;..." },
  { "key": "theme",       "value": "dark" },
  { "key": "language",    "value": "en" },
  { "key": "notifications","value": "enabled" },
  { "key": "secret",      "value": null }
]
```
