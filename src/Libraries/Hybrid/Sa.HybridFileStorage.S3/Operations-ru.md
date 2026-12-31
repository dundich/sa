# Запись и чтение объектов

[← Sa.HybridFileStorage.S3](Readme-ru.md) · [English](Operations.md)

## Логический путь через Hybrid

Получите `IHybridFileStorage` через DI и укажите имя настроенной корзины вместо `documents`.

```csharp
var file = hybridStorage.GetBasket("documents").ForTenant(42).Folder("reports").File("report.pdf");
await file.UploadAsync(source, ct);
FilePath address = file.Address;
await hybridStorage.File(address).DownloadAsync(destination, ct);
```

Как сохранить [логический адрес](../Sa.HybridFileStorage/Baskets-ru.md) между запросами.
Ниже приведены формат ключа и операции самого провайдера.

## Обзор

`S3FileStorage` реализует `IFileStorage` поверх S3-совместимых хранилищ (AWS S3, MinIO, DigitalOcean Spaces и др.). Файлы хранятся в бакете по структуре:

```
{Bucket}/{Basket}/{TenantId}/{FileName}
```

Ключевые особенности:
- **Автосоздание бакета** — если бакет не существует, создаётся при первой загрузке (потокобезопасно через `Interlocked.CompareExchange`)
- **Авто-MIME** — определяет `Content-Type` из расширения файла через `MimeTypeMap`
- **SigV4 подпись** — поддерживает AWS Signature Version 4
- **Потоковая передача** — потоки копируются напрямую без промежуточных буферов

## Формат File ID

```
s3://{basket}/{tenantId}/{fileName}
```

**Примеры:**
- `s3://uploads/42/document.pdf`
- `s3://media/7/video.mp4`
- `s3://share/100/data.bin`

## Примеры CRUD

### Загрузка из Stream

```csharp
using var stream = new MemoryStream(Encoding.UTF8.GetBytes("Hello, S3!"));
var result = await storage.UploadAsync(
    new UploadFileInput { FileName = "hello.txt", TenantId = 1 },
    stream, ct);

// Файл сохранён: mybucket/uploads/1/hello.txt
// Content-Type: text/plain (автоопределён из расширения)
```

### Загрузка больших файлов

```csharp
// Потоковая загрузка без загрузки в память
await using var fs = new FileStream(@"C:\large\data.zip", new FileStreamOptions
{
    Mode = FileMode.Open,
    Access = FileAccess.Read,
    Share = FileShare.Read,
    Options = FileOptions.Asynchronous | FileOptions.SequentialScan
});

var result = await storage.UploadAsync(
    new UploadFileInput { FileName = "data.zip", TenantId = 5 },
    fs, ct);
```

### Скачивание в память

```csharp
byte[]? downloaded = default;
await storage.DownloadAsync(result.Id.ToString(), async (stream, token) =>
{
    downloaded = await stream.ReadAllBytesAsync(token);
}, ct);
```

### Скачивание на диск

```csharp
await using var destination = new FileStream(@"C:\output\downloaded.pdf", FileMode.Create);
await storage.DownloadAsync(result.Id.ToString(), async (source, token) =>
    await source.CopyToAsync(destination, 1024 * 1024, token),  // 1 MB буфер
    ct);
```

### Получение метаданных

```csharp
var metadata = await storage.GetMetadataAsync(result.Id.ToString(), ct);
if (metadata != null)
{
    Console.WriteLine($"Корзина: {metadata.Basket}");       // uploads
    Console.WriteLine($"Тенант: {metadata.TenantId}");       // 42
    Console.WriteLine($"Имя: {metadata.FileName}");          // document.pdf
    Console.WriteLine($"Тип: {metadata.StorageType}");       // s3
}
```

`GetMetadataAsync` возвращает null для отсутствующего файла. Для разбора ID без обращения к хранилищу используйте `FileIdParser.TryParse`.

### Удаление

```csharp
bool deleted = await storage.DeleteAsync(result.Id.ToString(), ct);
// HEAD перед DELETE требует разрешения на чтение объекта. Если ключа нет, возвращается false.
```

### Временная ссылка

После проверки прав пользователя можно получить подписанный URL на конкретном провайдере S3.
Срок действия от одной секунды до семи дней. Для отсутствующего объекта возвращается null.

```csharp
if (storage is IFileUrlProvider links)
{
    Uri? url = await links.TryGetDownloadUrlAsync(result.Id, TimeSpan.FromMinutes(5), ct);
}
```
