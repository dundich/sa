# Подключение и SQL-запрос

[← Sa.Configuration.PostgreSql](Readme-ru.md) · [English](Connection.md)

## Стратегии подключения

У `PgConfigurationConnection` три формы — один и тот же вопрос «откуда данные», что и в остальном `Sa.Data.PostgreSql`:

| Стратегия | Владение | Когда подключение доступно |
|-----------|----------|----------------------------|
| `ConnectionString("…")` | источник создаёт и освобождает свой пул | сразу, при регистрации |
| `DataSource(IPgDataSource)` | владелец — вызывающий | сразу, при регистрации |
| `FromServices("key"?)` — **по умолчанию** | пул приложения (`PgDataSourceResolver`: keyed `IPgDataSource` → обычный `IPgDataSource` → `NpgsqlDataSource`) | с первой инициализации runtime |

Общий пул приложения:

```csharp
IPgDataSource appDataSource = IPgDataSource.Create(connectionString);

builder.Configuration.AddSaPostgreSqlConfiguration(
    appDataSource,
    new PostgreSqlConfigurationOptions { SelectSql = "SELECT key, value FROM app_settings" });
```

Либо пусть источник возьмёт зарегистрированный — ничего не создаётся и ничего не освобождается:

```csharp
builder.Services.AddSaPostgreSqlDataSource(b => b.FromConfiguration("Postgres"));

builder.Configuration.AddSaPostgreSqlConfiguration(
    new PostgreSqlConfigurationOptions { SelectSql = "SELECT key, value FROM app_settings" });

builder.Services.AddSaConfigurationRuntime(builder.Configuration);

var app = builder.Build();
await app.Services.GetRequiredService<ISaConfigurationReloader>()
    .EnsureInitializedAsync(app.Lifetime.ApplicationStopping);
```

`FromServices` — **позднее связывание**: конфигурация собирается до появления контейнера, поэтому источник резолвится при первой инициализации runtime. До этого слой БД не отдаёт ключей, значит такой источник нужно инициализировать до первого запроса (явно или хуком хоста — см. `SaDynamicInitialLoad`). Если значения нужны, пока строится `IServiceCollection`, используйте `ConnectionString`/`DataSource`. `AsOptional()` превращает нерезолвящийся источник в пустой слой вместо упавшего старта.

## Параметризованные запросы

Используйте `@parameters`, чтобы фильтровать настройки по клиенту или арендатору:

```csharp
builder.Configuration.AddSaPostgreSqlConfiguration(connectionString, new PostgreSqlConfigurationOptions
{
    SelectSql = "SELECT key, value FROM client_settings WHERE client_id = @client_id",
    Parameters = [new NpgsqlParameter("client_id", "acme-corp")]
});
```

Колонки читаются по позиции: запрос должен вернуть **ровно две** колонки, `(key, value)`. Всё остальное — ошибка на старте, в том числе трёхколоночная форма `(client, key, value)`: при чтении как `(key, value)` одна колонка беззвучно сдвинулась бы в другую. Параметры клонируются при каждой загрузке, поэтому один экземпляр options можно переиспользовать.
