# Sa.Configuration

[English](Readme.md)

`Sa.Configuration` собирает конфигурацию .NET из обычных источников — `appsettings.json`, переменных окружения, аргументов командной строки, файлов секретов и базы — и добавляет три вещи, которых нет в стандартном `Microsoft.Extensions.Configuration`:

- **секреты вместо хардкода** — в конфиге остаётся `{{sa_pg_password}}`, а реальное значение приходит из файла, переменной окружения или аргумента;
- **алиасы ключей** — плоское имя (`auth_base_url`) и вложенный путь (`sa:scope:api:auth:base_url`) начинают означать одно и то же;
- **клиентские оверлеи** — у каждого клиента свой корень с теми же именами ключей поверх общих значений, доступный как keyed `IConfiguration`.

Дополнительно пакет перезагружает только динамический слой и разбирает аргументы командной строки. Всё это работает поверх стандартного конвейера, поэтому в ASP.NET подключается одной строкой.

Начните с одной подстановки. Проверьте, что приложение прочитало значение, не выводя секрет в лог. Отдельные настройки клиентов понадобятся, когда значения начнут различаться.

## Установка

```bash
dotnet add package Sa.Configuration
```

## Быстрый старт

### 1. Подключаем пакет в `Program.cs`

```csharp
using Microsoft.AspNetCore.Builder;
using Sa.Configuration;

var builder = WebApplication.CreateBuilder(args);

// Аргументы + секреты из файлов/ENV/CLI. appsettings и переменные окружения хост
// уже добавил сам — повторно их никто не добавляет.
builder.Configuration.AddSaConfiguration();

var app = builder.Build();
```

### 2. Создаём файл секретов `secrets.txt`

```ini
# Postgres
sa_pg_host=localhost
sa_pg_user=postgres
sa_pg_port=5432
sa_pg_database=myapp
sa_pg_schema=public
sa_pg_password=superSecret123

# API ключи
api_key=abc123xyz
jwt_secret=h8k2m9p0
```

> ⚠️ Не забудьте добавить `secrets*.txt` в `.gitignore`!

### 3. Пишем плейсхолдеры в `appsettings.json`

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

### 4. Читаем конфигурацию как обычно

```csharp
var pgConn = app.Configuration["sa:pg:connection"];
// → "User ID=postgres;Password=superSecret123;Host=localhost;..."
```

## Оглавление

- [Источники и приоритет значений](Sources-ru.md)
- [Секреты и подстановки](Secrets-ru.md)
- [Псевдонимы и преобразования ключей](Keys-ru.md)
- [Настройки отдельных клиентов](Clients-ru.md)
- [Обновление настроек во время работы](Reload-ru.md)
- [Полный пример регистрации в DI](Registration-ru.md)

## Внешние динамические провайдеры

Получите `SaConfigurationRuntime.GetOrAdd(builder)` и вызовите `RegisterDynamicProvider(provider)`
до инициализации. Если слою нужен DI, добавьте `RegisterInitializer((services, ct) => ...)` и подключите
`services.AddSaConfigurationRuntime(builder)`. После ошибки инициализацию можно повторить.
После успеха следующие вызовы обновляют слой без повторной настройки.

## Лицензия

MIT
