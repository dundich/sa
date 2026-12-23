# Настройки клиентов и обновление на ходу

[← Sa.Configuration.PostgreSql](Readme-ru.md) · [English](Clients.md)

## Клиенты

Ядро читает общие значения; каждый клиент читает свои переопределения из такой же таблицы с фильтром по `client_id`. Имена ключей в обеих таблицах **одинаковые** — префикса и общего словаря нет, поэтому значения одного клиента не могут протечь ни в ядро, ни в другого клиента.

```sql
CREATE TABLE setting (
    key   TEXT PRIMARY KEY,
    value TEXT NOT NULL
);

INSERT INTO setting (key, value) VALUES
    ('s3_url',   'A'),
    ('theme',    'dark'),
    ('language', 'en');

CREATE TABLE client_settings (
    client_id TEXT NOT NULL,
    key       TEXT NOT NULL,
    value     TEXT NOT NULL,
    PRIMARY KEY (client_id, key)
);

INSERT INTO client_settings (client_id, key, value) VALUES
    ('client1', 's3_url', 'B1'),
    ('client1', 'theme',  'light'),
    ('client2', 's3_url', 'C'),
    ('client2', 'language', 'de');
```

Ядро — обычный запрос с двумя колонками:

```csharp
builder.Configuration.AddSaPostgreSqlConfiguration(
    PgConfigurationConnection.FromServices(),
    new PostgreSqlConfigurationOptions { SelectSql = "SELECT key, value FROM setting" });
```

Клиентский слой — один запрос, возвращающий `(client_id, key, value)` сразу по **всем** клиентам; реестр группирует строки по `client_id` и строит по корню на клиента. Шага discovery и запроса на каждого клиента нет.

```csharp
using Sa.Configuration.Clients;
using Sa.Data.PostgreSql;

public sealed class PgClientSettingsStore(IPgDataSource dataSource)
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

builder.Services.AddSingleton<PgClientSettingsStore>();

builder.Services.AddSaClientConfigurations(builder.Configuration, clients =>
{
    // Одна зависимость из DI (плюс токен) → строки по всем клиентам.
    clients.Add<PgClientSettingsStore>((store, ct) => store.LoadAllAsync(ct));
});
```

```csharp
IConfiguration core = app.Configuration;

core["s3_url"];                                       // "A"
clients.GetClient("client1")["s3_url"];               // "B1"
clients.GetClient("client2")["s3_url"];               // "C"
clients.GetClient("client1")["language"];             // "en" — фолбэк на ядро
clients.Clients;                                      // ["client1", "client2"]
```

Хранилище вызывается лениво при первом обращении и снова при каждом `ReloadDynamicAsync()`, поэтому строка, вставленная в `client_settings`, появляется без рестарта. Отдельный пул или другая база — это просто другой источник данных, который резолвит хранилище.

Правила наложения, keyed-инъекция и подключение/удаление в рантайме — в [Sa.Configuration](../Sa.Configuration/Clients-ru.md#клиенты-полные-правила).

## Обновление живой конфигурации

Когда строки в таблице изменены, приложение подхватывает новые значения так:

```csharp
// Обновить только слой БД — файлы на диске не перечитываются, а алиасы/плейсхолдеры
// пересчитываются от свежих значений:
await app.Services.GetRequiredService<ISaConfigurationReloader>()
    .ReloadDynamicAsync(cancellationToken);

// Полная перезагрузка (все провайдеры, включая файлы):
((IConfigurationRoot)app.Configuration).Reload();
```

Периодический опрос включается явно и регистрирует ровно одну hosted-службу:

```csharp
builder.Services.AddSaConfigurationRuntime(builder.Configuration, o =>
{
    o.DynamicReload = true;
    o.DynamicReloadInterval = TimeSpan.FromSeconds(15);
});
```

`Reload()` заменяет весь набор ключей: удалённые из БД строки исчезают, новые появляются. **Неудачная** загрузка оставляет предыдущий снимок на месте — временная проблема с БД никогда не обнулит работающую конфигурацию.

`LoadAsync` — асинхронный аналог `Load()`. Дополнительно он поднимает reload-токен провайдера, поэтому потребители, которые держат сам провайдер (а не `IConfigurationRoot`), увидят новый снимок. Конкурентные перезагрузки схлопываются в один запрос.
