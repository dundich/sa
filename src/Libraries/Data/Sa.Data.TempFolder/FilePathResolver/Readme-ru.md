# FilePathResolver — Sa.Data.TempFolder

[English](Readme.md)

Компонент-спутник пакета: пространство имён `Sa.Data.TempFolder.FilePathResolver` живёт в своей
папке и состоит из двух файлов.

| Файл | Содержимое |
|---|---|
| `FilePathResolver.cs` | `IFilePathResolver` (контракт), `IFileSystemService` (шов к файловой системе), `DefaultFileSystemService` (внутренняя дисковая реализация шва) и класс `FilePathResolver` — сам резолвер. |
| `Setup.cs` | `Setup.AddFilePathResolver(...)` — регистрация в DI по ключу. |

Завершите настройку перед параллельными вызовами `ResolvePath`. Изменение `WithMap` или `WithPossibleExtensions` очищает кеш. При подборе расширения сохраняется каталог исходного пути.

## Назначение

Резолвер превращает нечёткие / неточные пути, которые хранятся в базе данных
(`/storage/usbdisk1/mikopbx/astspool/monitor/2021/06/16/15/file.mp3`), в реальные пути файловой
системы (`/records/2021/06/16/15/file.mp3`).

Какую проблему он решает: путь в строке базы был записан на машине с уже несуществующей структурой
— диск смонтировали иначе, сменился корневой префикс, файл переехал под другой корень, либо
расширение отличается от указанного в строке. Обычный `File.Exists(dbPath)` на всё это отвечает
«нет»; резолвер вместо этого **ищет** файл под настроенным корнем и запоминает, как он нашёлся.

Компонент не зависит от самого temp-folder (ни `ITempFolder`, ни очистка, ни стратегия именования) —
только от файловой системы, и даже к ней идёт через шов (`IFileSystemService`), который можно
подменить фейком.

## Контракт — `IFilePathResolver`

```csharp
string? ResolvePath(string dbPath, bool asRelativePath = false);
```

- `dbPath` — путь в том виде, в каком он хранится в базе.
- `asRelativePath` — при `true` результат возвращается относительно `ConfiguredPath`, если
  найденный путь лежит под этим корнем.
- Возвращает найденный системный путь либо `null`, если файл найти не удалось. Отсутствующий файл
  — не исключение.

## Регистрация в DI — `Setup.cs`

```csharp
builder.Services.AddFilePathResolver("records", "/data/records",
    r => r.WithPossibleExtensions("mp3", "wav").WithDeepSearch(true));

// где-то дальше:
var resolver = sp.GetRequiredKeyedService<IFilePathResolver>("records");
string? full = resolver.ResolvePath(dbPath);
string? rel  = resolver.ResolvePath(dbPath, asRelativePath: true);
```

| Вызов | Описание |
|------|---------|
| `services.AddFilePathResolver(name, configuredPath, configure?)` | Регистрирует `IFilePathResolver` под ключом `name` — один хост может обслуживать несколько именованных корней с разными маппингами, расширениями и настройками поиска. |
| `services.AddFilePathResolver(configuredPath, configure?)` | То же под ключом по умолчанию `Setup.DefaultName` (`"default"`). |
| `sp.GetRequiredKeyedService<IFilePathResolver>(name)` | Резолвит инстанс (синглтон на ключ). Обычный `GetRequiredService<IFilePathResolver>()` keyed-сервисы не находит. |

- **Имена регистрации должны быть уникальны**: дубликат бросает `InvalidOperationException` при
  регистрации; `null`/пробелы в `name` или `configuredPath` → `ArgumentException`.
- **Регистрация ленивая**: инстанс строится при первом резолве, поэтому отсутствующий корень
  проявится как `DirectoryNotFoundException` там — но не при регистрации.
- `configure` выполняется один раз, при построении инстанса, и — та же флент-цепочка, что и при
  прямой сборке: `r => r.WithMap(...).WithPossibleExtensions(...).WithDeepSearch(true)`.
- **Шов к диску**: сначала keyed `IFileSystemService` (на конкретную регистрацию, по её имени),
  затем обычный, иначе — дисковая реализация по умолчанию:

```csharp
services.AddKeyedSingleton<IFileSystemService>("records", new FakeFileSystem());
```

## Оглавление

- [Поиск путей, кеш и обработка ошибок](Resolution-ru.md)
