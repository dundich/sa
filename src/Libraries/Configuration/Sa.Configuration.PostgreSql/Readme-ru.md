# Sa.Configuration.PostgreSql

[English](Readme.md)

Источник конфигурации, который читает настройки из таблицы PostgreSQL. Значения можно менять прямо в базе, а приложение подхватит их через `ReloadDynamicAsync()` — без редеплоя и рестарта.

Пакет дополняет **[Sa.Configuration](../Sa.Configuration)**: секреты в плейсхолдерах, алиасы ключей и клиентские оверлеи приходят из базового пакета, здесь — только источник данных и его настройки.

Подготовьте запрос с двумя колонками, ключом и значением. Дайте приложению права на чтение. Сначала проверьте одно значение, затем включайте обновление.

## Установка

```bash
dotnet add package Sa.Configuration.PostgreSql
```

## Быстрый старт

```csharp
using Sa.Configuration.PostgreSql;

var builder = WebApplication.CreateBuilder(args);

// Стратегия подключения отвечает «откуда», опции — «что читать».
builder.Configuration.AddSaPostgreSqlConfiguration(
    PgConfigurationConnection.ConnectionString("Host=localhost;Database=myapp;Username=app;Password=secret"),
    new PostgreSqlConfigurationOptions { SelectSql = "SELECT key, value FROM app_settings" });

var app = builder.Build();

// Чтение настроек
var theme = app.Configuration["theme"];          // → "dark"
var lang  = app.Configuration["language"];       // → "en"
```

Короткая форма `AddSaPostgreSqlConfiguration(options)` использует `PgConfigurationConnection.FromServices()`: зарегистрированный в приложении `IPgDataSource` (или `NpgsqlDataSource`) переиспользуется, второй пул не создаётся.

Опции проверяются сразу при регистрации источника, поэтому пустой запрос падает на этапе сборки хоста, а не при первой загрузке. Строку подключения валидирует её стратегия: `ConnectionString(...)` разбирает её сразу, `DataSource(...)` не принимает `null`.

## Оглавление

- [Подключение и SQL-запрос](Connection-ru.md)
- [Ключи и псевдонимы](Keys-ru.md)
- [Настройки клиентов и обновление на ходу](Clients-ru.md)
- [Схема таблицы, параметры и порядок загрузки](Reference-ru.md)

## Лицензия

MIT
