# Полный пример регистрации в DI

[← Sa.Configuration](Readme-ru.md) · [English](Registration.md)

## Полный пример DI

Статика + динамика ядра + два клиента, один пул соединений и никакой фоновой службы без явной просьбы:

```csharp
using Sa.Configuration;
using Sa.Configuration.Clients;
using Sa.Configuration.PostgreSql;

var builder = WebApplication.CreateBuilder(args);

// Статика: хост уже добавил appsettings/env/args, поэтому UseStandardSources здесь ничего не делает.
// Динамический источник читает общие значения через пул, зарегистрированный ниже.
builder.Configuration.AddSaConfiguration(sa =>
{
    sa.UseSecrets();                                   // {{placeholder}} + алиасы ключей
    sa.UseDynamic(new DatabaseConfigurationSource(
        new PostgreSqlConfigurationOptions { SelectSql = "SELECT key, value FROM setting" },
        PgConfigurationConnection.FromServices("orders")));
});

builder.Services.AddSaPostgreSqlDataSource("orders", b => b.FromConfiguration("Postgres"));
builder.Services.AddSingleton<IClientSettingsStore, PgClientSettingsStore>();

// Каждый клиент получает свой корень; ключи хранятся как есть, без префикса. Провайдер достаёт
// хранилище из DI и возвращает строки `(client_id, key, value)` сразу по всем клиентам.
builder.Services.AddSaClientConfigurations(builder.Configuration, clients =>
{
    clients.Add<IClientSettingsStore>((store, ct) => store.LoadAllAsync(ct));
});

builder.Services.AddSaConfigurationRuntime(builder.Configuration, runtime =>
{
    runtime.InitialLoad = SaDynamicInitialLoad.Hosted;   // до первого запроса
});

var app = builder.Build();

app.MapGet("/settings", (IConfiguration configuration, IClientConfigurations clients) => new
{
    Theme = configuration["theme"],                     // значение ядра
    S3Url = configuration["s3_url"],                    // значение ядра
    Clients = clients.Clients,                          // ["acme", "beta"]
});

app.MapGet("/settings/{client}", (string client, IClientConfigurations clients) =>
{
    IConfiguration view = clients.GetClient(client);
    return new
    {
        Client = client,
        Theme = view["theme"],
        S3Url = view["s3_url"],
        Language = view["language"],
    };
});

app.MapPost("/reload", async (ISaConfigurationReloader reloader) =>
    await reloader.ReloadDynamicAsync());

app.Run();
```

Провайдер за `clients.Add<IClientSettingsStore>(...)` — один запрос, плоские строки, группировку делает реестр:

```csharp
public interface IClientSettingsStore
{
    ValueTask<IReadOnlyList<ClientSetting>> LoadAllAsync(CancellationToken ct);
}

public sealed class PgClientSettingsStore(IPgDataSource dataSource) : IClientSettingsStore
{
    public async ValueTask<IReadOnlyList<ClientSetting>> LoadAllAsync(CancellationToken ct)
    {
        List<ClientSetting> rows = [];

        await dataSource.ExecuteReaderAsync(
            "SELECT client_id, key, value FROM client_settings",
            (reader, _) => rows.Add(new ClientSetting(
                reader.GetString(0), reader.GetString(1), reader.GetString(2))),
            initCommand: null,
            ct);

        return rows;
    }
}
```

Пример данных — таблица ядра и таблица клиентов:

```sql
CREATE TABLE setting (key TEXT PRIMARY KEY, value TEXT NOT NULL);

INSERT INTO setting (key, value) VALUES
    ('s3_url',   'A'),      -- значение ядра для всех клиентов
    ('theme',    'dark'),
    ('language', 'en');

CREATE TABLE client_settings (
    client_id TEXT NOT NULL,
    key       TEXT NOT NULL,
    value     TEXT NOT NULL,
    PRIMARY KEY (client_id, key)
);

INSERT INTO client_settings (client_id, key, value) VALUES
    ('acme', 's3_url',   'B1'),   -- acme перекрывает только s3_url
    ('acme', 'theme',    'light'),
    ('beta', 's3_url',   'C'),    -- у beta своё значение
    ('beta', 'language', 'de');
```

`GET /settings` → `s3_url` = `A`, `theme` = `dark`, `language` = `en`;
`GET /settings/acme` → `B1` / `light` / `en`;
`GET /settings/beta` → `C` / `dark` / `de`;
`GET /settings/unknown` → `A` / `dark` / `en`.
