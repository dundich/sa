# Загрузка, чтение и копирование файлов

[← Sa.HybridFileStorage](Readme-ru.md) · [English](Operations.md)

## Примеры CRUD

### Загрузка

Upload принимает имя корзины (контейнера), метаданные и `Stream`. Гибридный слой находит доступный провайдер, соответствующий корзине, и загружает файл.

```csharp
// Загрузка из Stream
using var stream = File.OpenRead(@"C:\temp\document.pdf");
var result = await storage.UploadAsync(
    basket: "documents",
    input: new UploadFileInput { FileName = "document.pdf", TenantId = 42 },
    fileStream: stream,
    cancellationToken: ct);

Console.WriteLine($"Загружено: {result.FileId}");
// Вывод: fs://documents/42/document.pdf
```

Копируем локальный файл напрямую:

```csharp
var result = await storage.CopyFromFileAsync(
    filePath: @"C:\temp\image.png",
    basket: "images",
    input: new UploadFileInput { FileName = "avatar.png", TenantId = 7 },
    ct: ct);
```

### Скачивание

Download делегирует поток файла колбэку `Func<Stream, CancellationToken, Task>`. Это избегает загрузки всего файла в память.

```csharp
// Обработка потока inline
bool found = await storage.DownloadAsync(result.FileId, async (stream, token) =>
{
    using var reader = new StreamReader(stream, Encoding.UTF8);
    string content = await reader.ReadToEndAsync(token);
    Console.WriteLine(content);
}, ct);

// Копирование в другой поток
using var destination = new FileStream(@"C:\output\copy.pdf", FileMode.Create);
await storage.DownloadAsync(result.FileId, async (source, token) =>
    await source.CopyToAsync(destination, 81920, token),
    ct);
```

### Удаление

```csharp
bool deleted = await storage.DeleteAsync(result.FileId, ct);
if (deleted)
    Console.WriteLine("Файл удалён.");
else
    Console.WriteLine("Файл не найден.");
```

### Получение метаданных

```csharp
var metadata = await storage.GetMetadataAsync(result.FileId, ct);
if (metadata != null)
{
    Console.WriteLine($"Корзина: {metadata.Basket}");
    Console.WriteLine($"Тенант:  {metadata.TenantId}");
    Console.WriteLine($"Имя:    {metadata.FileName}");
    Console.WriteLine($"Тип:    {metadata.StorageType}");
}
```

## Копирование между корзинами

Перемещайте или дублируйте файлы между корзинами (даже между разными провайдерами):

```csharp
// Копирование в пределах одной корзины
var copied = await storage.CopyToBasketAsync(
    fileId: "fs://documents/42/report.pdf",
    basket: "archive",
    ct: ct);

// Кастомизация метаданных при копировании
var renamed = await storage.CopyToBasketAsync(
    fileId: "fs://documents/42/report.pdf",
    basket: "backup",
    configure: meta => new UploadFileInput
    {
        TenantId = meta.TenantId,
        FileName = $"renamed-{meta.FileName}"  // меняем имя
    },
    ct: ct);
```

## Пакетные операции

Массовые параллельные операции с файлами, отчётами о прогрессе и обработкой ошибок:

```csharp
// Пакетное копирование с параллелизмом
var batchResult = await storage.CopyToScopeBatchAsync(
    fileIds:
    [
        "fs://documents/1/a.pdf",
        "fs://documents/2/b.pdf",
        "s3://uploads/3/c.pdf",
    ],
    basket: "archive",
    options: new BatchOptions
    {
        MaxDegreeOfParallelism = 8,
        ContinueOnError = true,
        OperationTimeout = TimeSpan.FromSeconds(30),
        Progress = new Progress<BatchOperationProgress>(p =>
        {
            Console.WriteLine($"{p.Completed}/{p.Total} — OK:{p.Succeeded} Fail:{p.Failed}");
        })
    },
    ct: ct);

foreach (var ok in batchResult.Succeeded)
    Console.WriteLine($"Скопировано: {ok.FileId}");

foreach (var err in batchResult.Failed)
    Console.WriteLine($"Ошибка #{err.Index}: {err.FileId} — {err.Exception.Message}");

// Или выбросить исключение при любой ошибке
batchResult.ThrowIfHasErrors();  // выбрасывает BatchOperationException<StorageResult>
```

### BatchResult&lt;T&gt;

| Член | Тип | Описание |
|------|-----|----------|
| `Succeeded` | `IReadOnlyList<T>` | Успешные результаты |
| `Failed` | `IReadOnlyList<BatchError>` | Ошибки с File ID и исключением |
| `Total` | `int` | Всего обработано элементов |
| `HasErrors` | `bool` | Были ли ошибки |
| `ThrowIfHasErrors()` | `void` | Выбрасывает `BatchOperationException<T>` при наличии ошибок |

### BatchOptions

| Свойство | Описание | По умолчанию |
|----------|----------|-------------|
| `MaxDegreeOfParallelism` | Одновременные операции | `4` |
| `ContinueOnError` | Продолжать после отдельных ошибок | `true` |
| `OperationTimeout` | Таймаут на операцию (`0` = бесконечно) | `0` |
| `Progress` | Отчётчик `IProgress<BatchOperationProgress>` | `null` |
