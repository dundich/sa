# Перехват операций и ограничение доступа

[← Sa.HybridFileStorage](Readme-ru.md) · [English](Policies.md)

## Перехватчики (Interceptors)

Хуки жизненного цикла для операций загрузки/скачивания/удаления. Реализуйте один из трёх интерфейсов:

```csharp
public interface IUploadInterceptor
{
    // Верните false для отклонения загрузки
    ValueTask<bool> CanUploadAsync(IFileStorage storage, UploadFileInput input, Stream fileStream, CancellationToken ct);
    ValueTask AfterUploadAsync(IFileStorage storage, StorageResult result, CancellationToken ct);
    ValueTask OnUploadErrorAsync(IFileStorage storage, Exception exception, CancellationToken ct);
}

public interface IDownloadInterceptor { /* CanDownloadAsync / AfterDownloadAsync / OnDownloadErrorAsync */ }
public interface IDeleteInterceptor  { /* CanDeleteAsync / AfterDeleteAsync / OnDeleteErrorAsync */ }
```

Пример — блокировка загрузки конкретных расширений:

```csharp
public class DeniedExtensionInterceptor : IUploadInterceptor
{
    private static readonly HashSet<string> DeniedExtensions = ["exe", "bat", "cmd"];

    public ValueTask<bool> CanUploadAsync(IFileStorage storage, UploadFileInput input, Stream fileStream, CancellationToken ct)
    {
        var ext = Path.GetExtension(input.FileName)?.TrimStart('.').ToLowerInvariant();
        return ValueTask.FromResult(!DeniedExtensions.Contains(ext));
    }

    public ValueTask AfterUploadAsync(IFileStorage storage, StorageResult result, CancellationToken ct)
        => ValueTask.CompletedTask;

    public ValueTask OnUploadErrorAsync(IFileStorage storage, Exception exception, CancellationToken ct)
        => ValueTask.CompletedTask;
}
```

Регистрация перехватчиков через fluent builder:

```csharp
builder.Services.AddSaHybridFileStorage(cfg => cfg
    .ConfigureInterceptors((sp, container) =>
    {
        container.AddUploadInterceptor(new DeniedExtensionInterceptor());
        container.AddDownloadInterceptor(new LoggingDownloadInterceptor());
    }));
```

Встроенные логгирующие перехватчики доступны через `.AddLogging()`.

## Режим «только чтение»

Установите `IsReadOnly = true` для любого провайдера, чтобы запретить запись. Попытки записи вызывают `HybridFileStorageWritableException`:

```csharp
builder.Services.AddSaFileSystemFileStorage("readonly", b => b
    .Options(ob => ob.Configure(x =>
    {
        x.IsReadOnly = true; // загрузки/удаления будут завершаться ошибкой
    }))
    .TempFolder(tb => tb.Options(ob => ob.Configure(folder =>
        folder.RootPath = @"C:\readonly\data"))));
```

## Справочник настроек

### FileSystemStorageOptions

| Свойство | Описание | По умолчанию |
|----------|----------|-------------|
| `Basket` | Имя контейнера (scopes) | `"share"` |
| `StorageType` | Префикс схемы в File ID | `"fs"` |
| `IsReadOnly` | Запрет записи | `false` |

Корень хранилища и политика ввода-вывода настраиваются на именованном temp-folder через
обязательный канал `TempFolder(...)` (`RootPath`, `MaxAge`, `TouchDebounce`, ...). Регистрация
только именованная: `AddSaFileSystemFileStorage(name, b => b…TempFolder(…))`. См.
[`Sa.HybridFileStorage.FileSystem/Readme-ru.md`](../Sa.HybridFileStorage.FileSystem/Readme-ru.md)
про pre/post-инициализацию, привязку конфигурации и миграцию с `BasePath`.

### S3FileStorageOptions

| Свойство | Описание | По умолчанию |
|----------|----------|-------------|
| `Endpoint` | URL S3-эндпоинта | *(обязательно)* |
| `AccessKey` | Ключ доступа S3 | *(обязательно)* |
| `SecretKey` | Секретный ключ S3 | *(обязательно)* |
| `Bucket` | Имя бакета | *(обязательно)* |
| `Basket` | Имя контейнера | `"share"` |
| `Region` | Регион для SigV4 подписи | `"eu-central-1"` |
| `StorageType` | Префикс схемы в File ID | `"s3"` |
| `IsReadOnly` | Запрет записи | `false` |
| `TotalRequestTimeout` | Таймаут одного запроса | `180 сек` |
| `ConnectionPoolLifetime` | Время жизни пула соединений | `15 мин` |
| `HandlerLifetime` | Время жизни handler'а HttpClient | `∞` (бесконечность) |

Настраивается через стандартный конвейер options — см.
[`Sa.HybridFileStorage.S3/Readme-ru.md`](../Sa.HybridFileStorage.S3/Readme-ru.md)
про pre/post-инициализацию, привязку конфигурации и валидацию.

### PostgresFileStorageOptions

Опции плоские (без вложенных `PartOptions`/`CleanupOptions`/`StorageOptions`):

| Свойство | Описание | По умолчанию |
|----------|----------|-------------|
| `SchemaName` | Схема PostgreSQL (автоопределяется из search_path, если не задано) | `"public"` |
| `TableName` | Таблица для данных файлов | `"files"` |
| `StorageType` | Префикс схемы в File ID | `"pg"` |
| `Basket` | Имя контейнера | `"share"` |
| `PgPartBy` | Гранулярность партиционирования | `PgPartBy.Day` |
| `MigrationScheduleForwardDays` | Дней заранее для предсоздания партиций | `2` |
| `ExpireDays` | Порог автоочистки (дней) | `365 * 3` |
| `IsReadOnly` | Запрет записи | `false` |

### InMemoryFileStorageOptions

| Свойство | Описание | По умолчанию |
|----------|----------|-------------|
| `Basket` | Имя контейнера | `"share"` |
| `MaxSizeBytes` | Лимит в байтах (`0` = без лимита) | `1 GB` |
| `IsReadOnly` | Запрет записи | `false` |
