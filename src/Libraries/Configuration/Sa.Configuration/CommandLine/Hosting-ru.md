# Передача аргументов в .NET Host

[← Arguments — Парсинг аргументов командной строки](Readme-ru.md) · [English](Hosting.md)

## Интеграция с Microsoft.Extensions.Configuration

Регистрация аргументов командной строки как источника `IConfiguration`:

```csharp
using Microsoft.Extensions.Configuration;
using Sa.Configuration.CommandLine;

var configuration = new ConfigurationBuilder()
    .AddSaCommandLine(args)        // <-- добавляет CLI аргументы как источник конфига
    .AddJsonFile("appsettings.json", optional: true)
    .Build();

// Доступ через индексатор IConfiguration — ключи тоже без тире
var db = configuration["db"];
var port = configuration["port"];
```

Как и индексатор, `configuration["sa__pg__host"]` и `configuration["sa:pg:host"]` резолвят одно
значение, потому что провайдер нормализует запрошенный ключ — см. [Разделители ключей](Parsing-ru.md#разделители-ключей).

Порядок важен: источники, зарегистрированные **позже**, переопределяют ранние. Размещайте `AddSaCommandLine` перед JSON/файловыми источниками, если хотите, чтобы CLI имел приоритет:

```csharp
new ConfigurationBuilder()
    .AddJsonFile("appsettings.json")      // базовые значения по умолчанию
    .AddSaCommandLine(args)                // переопределения из CLI
    .Build();
```

## Запуск приложения

### Из терминала

```bash
# Длинные флаги с разделителем пробелом
dotnet run --project MyApp.dll --db production --port 5432 --debug

# Синтаксис с равно
dotnet run --project MyApp.dll --db=production --port=5432

# Смешанные форматы
dotnet run -- -d --db=prod -p 3306 --ttl 30s
```

### Из Visual Studio / VS Code

Установите аргументы в launchSettings.json:

```json
{
  "profiles": {
    "MyApp": {
      "commandName": "Project",
      "commandLineArgs": "--db test --port 9999 --debug --ttl 00:01:00"
    }
  }
}
```
