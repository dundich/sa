# Типы результатов и ошибки

[← Sa.HybridFileStorage](Readme-ru.md) · [English](Reference.md)

## Доменные типы

### StorageResult

Сохраняйте исходную строку `FileId`. Свойство `Id` разбирает её с учётом формата провайдера.
`AbsoluteUrl` может быть путём на диске, идентификатором или адресом объекта.
`DownloadUrl` возвращает только HTTP(S)-адрес, доступ к которому может требовать авторизации.

```csharp
public sealed record StorageResult
{
    public required string FileId { get; init; }
    public FileIdFormat Format { get; init; }
    public FileId Id { get; }
    public required string AbsoluteUrl { get; init; }
    public Uri? DownloadUrl { get; }
    public required string StorageType { get; init; }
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

Неизменяемые метаданные, полученные через `GetMetadataAsync`.

```csharp
public sealed class FileMetadata
{
    public long? Length { get; init; }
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
