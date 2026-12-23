# Загрузка, чтение и удаление файлов

[← Sa.HybridFileStorage.FileSystem](Readme-ru.md) · [English](Operations.md)

## Формат File ID

```
fs://{basket}/{tenantId}/{fileName}
```

**Примеры:**
- `fs://documents/42/report.pdf`
- `fs://uploads/7/avatar.png`
- `fs://share/100/data.bin`
- `fs://share/7/sub/dir/file.txt` — вложенный `FileName` сохраняет свои директории

> Примечание: ведущие разделители в `FileName` удаляются, обратные слеши считаются
> разделителями, а File ID всегда использует `/` — вложенные имена читаются одинаково на любой ОС.
> На диске раскладка повторяет ID (`{RootPath}/{basket}/{tenantId}/{fileName}`).

## Примеры CRUD

Ниже `storage` — это зарегистрированный `IFileStorage`, а `hybridStorage` — `IHybridFileStorage`
из ядра:

```csharp
var storage = sp.GetRequiredService<IFileStorage>();
// несколько хранилищ в одном хосте: sp.GetRequiredKeyedService<IFileStorage>("documents")
```

### Загрузка из Stream

```csharp
using var stream = new MemoryStream(Encoding.UTF8.GetBytes("Hello, world!"));
var result = await storage.UploadAsync(
    new UploadFileInput { FileName = "hello.txt", TenantId = 1 },
    stream, ct);

// Файл создан: {RootPath}/documents/1/hello.txt
// File ID: fs://documents/1/hello.txt
```

### Загрузка из файла

Используйте `CopyFromFileAsync` из ядра `Sa.HybridFileStorage`:

```csharp
var result = await hybridStorage.CopyFromFileAsync(
    filePath: @"C:\temp\large-video.mp4",
    basket: "media",
    input: new UploadFileInput { FileName = "video.mp4", TenantId = 5 },
    bufferSize: 1024 * 1024,  // 1 MB буфер для больших файлов
    ct: ct);
```

### Скачивание в память

```csharp
byte[]? downloaded = default;
await storage.DownloadAsync(result.FileId, async (stream, token) =>
{
    downloaded = await stream.ReadAllBytesAsync(token);
}, ct);
```

### Скачивание на диск

```csharp
using var destination = new FileStream(@"C:\output\downloaded.pdf", FileMode.Create);
await storage.DownloadAsync(result.FileId, async (source, token) =>
    await source.CopyToAsync(destination, 81920, token),
    ct);
```

### Получение метаданных

```csharp
var metadata = await storage.GetMetadataAsync(result.FileId, ct);
if (metadata != null)
{
    Console.WriteLine($"Корзина: {metadata.Basket}");       // documents
    Console.WriteLine($"Тенант: {metadata.TenantId}");       // 42
    Console.WriteLine($"Имя: {metadata.FileName}");          // report.pdf
    Console.WriteLine($"Тип: {metadata.StorageType}");       // fs
}
```

`GetMetadataAsync` разбирает и оформляет File ID, как провайдеры S3 и Postgres: он отвечает для любого
корректного ID, принадлежащего этому хранилищу, не проверяя наличие файла на диске (только in-memory
провайдер ищет запись). Отсутствие файла сообщают `DownloadAsync` / `DeleteAsync`, а `Basket` в
результате всегда равен настроенному.

### Удаление

```csharp
bool deleted = await storage.DeleteAsync(result.FileId, ct);
// true  — файл существовал и удалён
// false — файла нет, или преходящий сбой пережил все повторы temp-folder
```
