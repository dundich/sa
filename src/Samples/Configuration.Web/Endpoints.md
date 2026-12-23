# Endpoint code and responses

[← Configuration.Web](README.md) · [Русский](Endpoints-ru.md)

## Key Code

### Program.cs

```csharp
var builder = WebApplication.CreateSlimBuilder(args);

// Static layer: the host already added appsettings/env/args. Sa adds the secret pass.
builder.Configuration.AddSaConfiguration(sa => sa.UseSecrets());

const string PG_KEY = "sa:pg:connection";
string connectionString = builder.Configuration[PG_KEY]
    ?? throw new ArgumentException(PG_KEY);

using var ds = IPgDataSource.Create(connectionString);

// Two tables: `setting` holds the shared core values, `client_settings` holds the clients'
// overrides split by client_id. The key names are the same in both tables.
ds.ExecuteScalar("""
    CREATE TABLE IF NOT EXISTS setting (
        key   TEXT PRIMARY KEY,
        value TEXT NOT NULL
    );

    INSERT INTO setting (key, value) VALUES
        ('s3_url',        'A'),
        ('theme',         'dark'),
        ('language',      'en'),
        ('notifications', 'enabled')
    ON CONFLICT DO NOTHING;

    CREATE TABLE IF NOT EXISTS client_settings (
        client_id TEXT NOT NULL,
        key       TEXT NOT NULL,
        value     TEXT NOT NULL,
        PRIMARY KEY (client_id, key)
    );

    INSERT INTO client_settings (client_id, key, value) VALUES
        ('acme', 's3_url',        'B1'),
        ('acme', 'theme',         'light'),
        ('acme', 'notifications', 'disabled'),
        ('beta', 's3_url',        'C'),
        ('beta', 'language',      'de')
    ON CONFLICT DO NOTHING;
""", null).Wait();

// Dynamic layer: the core values come from `setting`, through the application's own pool.
builder.Configuration.AddSaPostgreSqlConfiguration(
    PgConfigurationConnection.DataSource(ds),
    new PostgreSqlConfigurationOptions
    {
        SelectSql = "SELECT key, value FROM setting",
    });

// Client layer: one query returns every client's rows, the registry groups them by client_id and
// builds a root per client. Keys are stored verbatim — no prefix.
builder.Services.AddSaClientConfigurations(builder.Configuration, clients =>
{
    clients.Add<IPgDataSource>(static (dataSource, cancellationToken) =>
        ReadClientSettingsAsync(dataSource, cancellationToken));
});

builder.Services.AddSingleton(ds);

// A known client can be injected by key: the service constructor receives acme's own root.
builder.Services.AddSingleton<AcmeStorage>();

// Runtime: reload on demand (no background timer unless DynamicReload is switched on). One
// ReloadDynamicAsync refreshes the core and the client roots.
builder.Services.AddSaConfigurationRuntime(builder.Configuration);

var app = builder.Build();

var settingsApi = app.MapGroup("/settings");

// Base (core) values and the clients reported by the provider.
settingsApi.MapGet("/", (IConfiguration configuration, IClientConfigurations clients) => new Settings[] {
    new (Key: PG_KEY, Value: MaskPassword(configuration[PG_KEY])),
    new (Key: "s3_url", Value: configuration["s3_url"]),
    new (Key: "theme", Value: configuration["theme"]),
    new (Key: "language", Value: configuration["language"]),
    new (Key: "notifications", Value: configuration["notifications"]),
    new (Key: "secret", Value: configuration["secret"]),
    new (Key: "clients", Value: string.Join(", ", clients.Clients))
});

// One client: its own root laid over the core values. An unknown client reads the core only.
settingsApi.MapGet("/{client}", (string client, IClientConfigurations clients) =>
{
    IConfiguration clientConfiguration = clients.GetClient(client);

    return new Settings[] {
        new (Key: "s3_url", Value: clientConfiguration["s3_url"]),
        new (Key: "theme", Value: clientConfiguration["theme"]),
        new (Key: "language", Value: clientConfiguration["language"]),
        new (Key: "notifications", Value: clientConfiguration["notifications"]),
        new (Key: "secret", Value: clientConfiguration["secret"]),
    };
});

// Keyed injection for a known client: the client's root arrives through the constructor, so the
// handler never touches the registry. `/settings/acme` is a literal route, so it wins over
// `/settings/{client}`.
settingsApi.MapGet("/acme", (AcmeStorage acme) => new Settings[] {
    new (Key: "s3_url", Value: acme.S3Url),
    new (Key: "theme", Value: acme.Theme),
    new (Key: "language", Value: acme.Language),
    new (Key: "notifications", Value: acme.Notifications),
});

// Refresh the dynamic layer only: files on disk are not re-read. The client providers are re-read
// in the same call.
settingsApi.MapPost("/reload", async (ISaConfigurationReloader reloader) =>
{
    await reloader.ReloadDynamicAsync();
    return Results.Ok();
});

// The client provider: flat (client_id, key, value) rows read by one query.
static async ValueTask<IReadOnlyList<ClientSetting>> ReadClientSettingsAsync(
    IPgDataSource dataSource,
    CancellationToken cancellationToken)
{
    List<ClientSetting> rows = [];

    await dataSource.ExecuteReaderAsync(
        "SELECT client_id, key, value FROM client_settings",
        (reader, _) => rows.Add(new ClientSetting(
            reader.GetString(0), reader.GetString(1), reader.GetString(2))),
        initCommand: null,
        cancellationToken);

    return rows;
}

public static class DemoClients
{
    public const string Acme = "acme";
}

// A known client resolved from the container by key: the constructor receives acme's own root,
// already laid over the core values.
public sealed class AcmeStorage([FromKeyedServices(DemoClients.Acme)] IConfiguration configuration)
{
    public string? S3Url => configuration["s3_url"];
    public string? Theme => configuration["theme"];
    public string? Language => configuration["language"];
    public string? Notifications => configuration["notifications"];
}
```

### Expected responses

`GET /settings` — core values and the clients reported by the provider:

```json
[
  { "key": "sa:pg:connection", "value": "Username=postgres;Password=***;Host=localhost;Port=5432;Database=postgres;Pooling=True;Search Path=public;Command Timeout=180" },
  { "key": "s3_url",           "value": "A" },
  { "key": "theme",            "value": "dark" },
  { "key": "language",         "value": "en" },
  { "key": "notifications",    "value": "enabled" },
  { "key": "secret",           "value": "ENCRYPTED DEMO SECRET" },
  { "key": "clients",          "value": "acme, beta" }
]
```

`GET /settings/acme` — the literal route: acme's root injected into `AcmeStorage` by key. Only the
rows that exist change, and this route exposes just the four fields the service reads:

```json
[
  { "key": "s3_url",        "value": "B1" },
  { "key": "theme",         "value": "light" },
  { "key": "language",      "value": "en" },
  { "key": "notifications", "value": "disabled" }
]
```

`GET /settings/beta` — the `{client}` route: `s3_url` = `C`, `language` = `de`, everything else from
the core.

Note the password is masked: `NpgsqlConnectionStringBuilder` normalises the keywords it
round-trips, so the output reads `Username=…` / `Search Path=…` rather than the
`User ID=…` / `SearchPath=…` spelling used in `secrets.txt`. The value is a re-render of the
connection string, not the raw one.
