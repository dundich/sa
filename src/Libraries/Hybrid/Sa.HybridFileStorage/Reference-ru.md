# Типы результатов и ошибки

[← Sa.HybridFileStorage](Readme-ru.md) · [English](Reference.md)

## Доменные типы

### StorageResult

Результат операции загрузки. Содержит канонический File ID и публичный URL.

```csharp
public sealed record StorageResult(
    string FileId,          // напр. "fs://documents/42/report.pdf"
    string AbsoluteUrl,     // напр. "C:\data\files\documents\42\report.pdf"
    string StorageType,     // напр. "fs", "s3", "pg", "mem"
    DateTimeOffset UploadedAt);
```

### UploadFileInput

Входные метаданные для загрузки.

```csharp
public sealed record UploadFileInput
{
    public int TenantId { get; init; }              // по умолчанию 0
    public string FileName { get; init; } = "";     // обязательно при валидации
    public static UploadFileInput Empty { get; }    // предварительно созданный пустой экземпляр
}
```

### FileMetadata

Неизменяемые метаданные, полученные через `GetMetadataAsync`.

```csharp
public sealed class FileMetadata
{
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
