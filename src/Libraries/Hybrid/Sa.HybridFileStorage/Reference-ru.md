# Типы результатов и ошибки

[← Sa.HybridFileStorage](Readme-ru.md) · [English](Reference.md)

## Доменные типы

### StorageResult

Для поиска по пути сохраняйте `file.Address`, для прямого доступа по ключу провайдера — `Id.ToString()`. Адрес HTTP(S) может требовать авторизации.
Для S3 используйте `IFileUrlProvider.TryGetDownloadUrlAsync`, если нужна временная ссылка.

```csharp
public sealed record StorageResult
{
    public required FileId Id { get; init; }
    public string StorageType => Id.StorageType;
    public string? LocalPath { get; init; }
    public Uri? DownloadUrl { get; init; }
    public DateTimeOffset UploadedAt { get; init; }
}
```

### UploadFileInput

Входные метаданные для загрузки.

```csharp
public sealed record UploadFileInput
{
    public int TenantId { get; init; }              // по умолчанию 0
    public string FileName { get; init; } = "";     // обязательно при валидации
    public FileWriteMode Mode { get; init; } = FileWriteMode.Overwrite;
    public string? ContentType { get; init; }
    public FailoverMode Failover { get; init; } = FailoverMode.OnAnyError;
    public static UploadFileInput Empty { get; }    // предварительно созданный пустой экземпляр
}
```

### FileMetadata

Неизменяемые метаданные, полученные через `TryGetInfoAsync`.

```csharp
public sealed class FileMetadata
{
    public long? Length { get; init; }
    public string? ContentType { get; init; }
    public string? ETag { get; init; }
    public DateTimeOffset? CreatedAt { get; init; }
    public DateTimeOffset? LastModifiedAt { get; init; }
    public required string Basket { get; init; }
    public required string FileName { get; init; }
    public int TenantId { get; init; }
    public required string StorageType { get; init; }
}
```

## Исключения

| Исключение | Когда выбрасывается |
|------------|-------------------|
| `HybridFileStorageNoAvailableException` | Нет доступного хранилища для операции: для корзины не зарегистрирован провайдер, ни одно хранилище не распознало file ID, либо все кандидаты отклонены интерсептором |
| `HybridFileStorageWritableException` | Попытка записи (upload или delete), когда все хранилища-кандидаты — «только чтение» |
| `HybridFileStorageAggregateException` | Ошибки провайдеров собраны при failover, и ни одно хранилище не дало ответа |
| `BatchOperationException<T>` | Выбрасывается `BatchResult.ThrowIfHasErrors()`, если хотя бы один элемент пакета завершился ошибкой |


## Метаданные и телеметрия

S3 возвращает размер, тип содержимого, ETag и время изменения из HEAD. На диске доступны
размер и даты файла. InMemory хранит размер, тип и даты в памяти. PostgreSQL читает
размер, тип, ETag, время создания и изменения.
Неизвестные даты и ETag равны null. Если тип содержимого не записан, он определяется
по расширению с резервным значением `application/octet-stream`.

Для подписки передайте `HybridStorageTelemetry.Name` (`Sa.HybridFileStorage`) в
`AddSource` для трассировок и `AddMeter` для метрик. SDK выбирает приложение.
Каждая попытка обращения к провайдеру создаёт отдельный span `file.upload`,
`file.download`, `file.metadata` или `file.delete`. Копирование видно как чтение и запись.

| Метрика | Значение |
|---|---|
| `sa.hybrid.operations` | Попытки, включая промахи и отмены |
| `sa.hybrid.duration` | Время попытки в секундах |
| `sa.hybrid.bytes` | Прочитанные байты, включая частичное чтение и повторы |
| `sa.hybrid.failovers` | Переходы к следующему провайдеру после ошибки или промаха |
| `sa.hybrid.errors` | Ошибки без отмены вызывающим кодом |

Метки содержат только `operation`, `storage.type` и, где применимо, `outcome`.

Исключения из обработчиков метрик и трассировки не меняют результат обращения
к хранилищу. Даже если подписчик выбросит исключение при завершении записи,
Hybrid вернёт результат провайдера и не повторит запись в следующем хранилище.
