# Sa.Configuration

[Русский](Readme-ru.md)

`Sa.Configuration` assembles .NET configuration from the usual sources — `appsettings.json`, environment variables, command-line arguments, secret files and a database — and adds three things the standard `Microsoft.Extensions.Configuration` does not have:

- **secrets instead of hardcoding** — the config keeps `{{sa_pg_password}}` and the real value comes from a file, an environment variable or an argument;
- **key aliases** — a flat name (`auth_base_url`) and a nested path (`sa:scope:api:auth:base_url`) start meaning the same thing;
- **per-client overlays** — every client gets its own root with the same key names over the shared values, reachable as a keyed `IConfiguration`.

On top of that, the package reloads only the dynamic layer and parses command-line arguments. All of it plugs into the standard pipeline, so an ASP.NET app needs one line.

Start with a single placeholder. Check the resolved value locally without logging the secret. Add client overrides only when clients need different values.

## Installation

```bash
dotnet add package Sa.Configuration
```

## Quick start

### 1. Wire up the package in `Program.cs`

```csharp
using Microsoft.AspNetCore.Builder;
using Sa.Configuration;

var builder = WebApplication.CreateBuilder(args);

// Arguments + secrets from files/ENV/CLI. appsettings and environment variables are
// already added by the host — nothing is added twice.
builder.Configuration.AddSaConfiguration();

var app = builder.Build();
```

### 2. Create a secrets file `secrets.txt`

```ini
# Postgres
sa_pg_host=localhost
sa_pg_user=postgres
sa_pg_port=5432
sa_pg_database=myapp
sa_pg_schema=public
sa_pg_password=superSecret123

# API keys
api_key=abc123xyz
jwt_secret=h8k2m9p0
```

> ⚠️ Don't forget to add `secrets*.txt` to `.gitignore`!

### 3. Write placeholders in `appsettings.json`

```json
{
  "secret": "{{sa_secret}}",

  "sa": {
    "pg": {
      "connection": "User ID={{sa_pg_user}};Password={{sa_pg_password}};Host={{sa_pg_host}};Port={{sa_pg_port}};Database={{sa_pg_database}};Pooling=true;SearchPath={{sa_pg_schema}};Command Timeout=180;"
    }
  },

  "ExternalApi": {
    "ApiKey": "{{api_key}}"
  }
}
```

### 4. Read the configuration as usual

```csharp
var pgConn = app.Configuration["sa:pg:connection"];
// → "User ID=postgres;Password=superSecret123;Host=localhost;..."
```

## Guides

[Browse the guides on GitHub](https://github.com/dundich/Sa/tree/main/src/Libraries/Configuration/Sa.Configuration)

- [Choose sources and set precedence](Sources.md)
- [Resolve secrets and placeholders](Secrets.md)
- [Rename keys and transform values](Keys.md)
- [Configure client overrides](Clients.md)
- [Reload dynamic settings](Reload.md)
- [Complete DI example](Registration.md)

## External dynamic providers

Obtain the builder's runtime through `SaConfigurationRuntime.GetOrAdd(builder)`. Register a layer
with `RegisterDynamicProvider(provider)` before initialization. Use `RegisterInitializer((services, ct) => ...)`
for setup that needs DI and attach the runtime with `services.AddSaConfigurationRuntime(builder)`.
A failed initialization can be retried. After success, subsequent passes reload the layer without repeating setup.

## License

MIT
