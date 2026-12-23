# Arguments — Парсинг аргументов командной строки

[English](Readme.md)

Парсинг и потребление аргументов командной строки в .NET-приложениях через простой dictionary-like API. Поддерживает форматы `--flag=value`, `--flag value`, короткие опции (`-x`) и типизированные геттеры.

## Быстрый старт

```csharp
using Sa.Configuration.CommandLine;

// Парсим args (по умолчанию берёт Environment.GetCommandLineArgs())
var args = new Arguments(args);

// Доступ через индексатор (возвращает null, если ключ отсутствует) — ключи без ведущих тире
string? db    = args["config_db"];
string? file  = args["config_file"];
bool?   debug = args.GetBool("debug");     // true/1/yes/on → true; null если флаг отсутствует

// Типизированные помощники (возвращают nullable, null при отсутствии/невалидности)
int?     port    = args.GetInt("port");
float?   timeout = args.GetFloat("timeout");
long?    offset  = args.GetLong("offset");
TimeSpan? ttl    = args.GetTimeSpan("ttl");
bool?    verbose = args.GetBool("v");      // "true"/"1"/"yes"/"on" → true
```

### Минимальное консольное приложение

```csharp
using Sa.Configuration.CommandLine;

var arguments = new Arguments(args);

Console.WriteLine($"БД:    {arguments["db"]    ?? "(по умолчанию)"}");
Console.WriteLine($"Порт:  {arguments.GetInt("port")    ?? 5432}");
Console.WriteLine($"Debug: {arguments.GetBool("debug") == true}");
Console.WriteLine($"TTL:   {arguments.GetTimeSpan("ttl") ?? TimeSpan.Zero}");
```

Запуск:

```bash
dotnet run -- --db mydb --port 9999 --debug --ttl 00:05:00 -v
```

Вывод:

```
БД:    mydb
Порт:  9999
Debug: True
TTL:   00:05:00
```

## Поддерживаемые форматы

| Формат | Ввод в CLI | Ключ в словаре | Значение |
|--------|-----------|---------------|---------|
| Длинный флаг + пробел | `--key value` | `"key"` | `"value"` |
| Равно | `--key=value` | `"key"` | `"value"` |
| Короткий флаг + пробел | `-k value` | `"k"` | `"value"` |
| Короткое равно | `-k=v` | `"k"` | `"v"` |
| Булев флаг | `--debug` | `"debug"` | `"true"` |
| Значение в кавычках | `--name "hello world"` | `"name"` | `"hello world"` |
| Отрицательное значение | `--offset -5` | `"offset"` | `"-5"` |

## Оглавление

- [Разбор ключей и особые случаи](Parsing-ru.md)
- [Передача аргументов в .NET Host](Hosting-ru.md)
