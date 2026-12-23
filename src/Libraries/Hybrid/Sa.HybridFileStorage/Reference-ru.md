# Типы результатов и ошибки

[← Sa.HybridFileStorage](Readme-ru.md) · [English](Reference.md)

## Доменные типы

### StorageResult

Сохраняйте `Id.ToString()`. Адрес HTTP(S) может требовать авторизации.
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


## Источники метаданных

S3 возвращает размер, тип содержимого, ETag и время изменения из HEAD. На диске доступны
размер и даты файла. InMemory хранит размер, тип и даты в памяти. PostgreSQL читает
размер из столбца `size`. День партиции не определяет точное время создания.
Неизвестные даты и ETag равны null. Если тип содержимого не записан, он определяется
по расширению с резервным значением `application/octet-stream`.
