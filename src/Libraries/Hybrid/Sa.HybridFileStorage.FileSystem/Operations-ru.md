# Загрузка, чтение и удаление файлов

[← Sa.HybridFileStorage.FileSystem](Readme-ru.md) · [English](Operations.md)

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
await storage.DownloadAsync(result.Id.ToString(), async (stream, token) =>
{
    downloaded = await stream.ReadAllBytesAsync(token);
}, ct);
```

### Скачивание на диск

```csharp
using var destination = new FileStream(@"C:\output\downloaded.pdf", FileMode.Create);
await storage.DownloadAsync(result.Id.ToString(), async (source, token) =>
    await source.CopyToAsync(destination, 81920, token),
    ct);
```

### Получение метаданных

```csharp
var metadata = await storage.GetMetadataAsync(result.Id.ToString(), ct);
if (metadata != null)
{
    Console.WriteLine($"Корзина: {metadata.Basket}");       // documents
    Console.WriteLine($"Тенант: {metadata.TenantId}");       // 42
    Console.WriteLine($"Имя: {metadata.FileName}");          // report.pdf
    Console.WriteLine($"Тип: {metadata.StorageType}");       // fs
}
```

`GetMetadataAsync` возвращает null для отсутствующего файла. Для разбора ID без обращения к хранилищу используйте `FileIdParser.TryParse`.

### Удаление

```csharp
bool deleted = await storage.DeleteAsync(result.Id.ToString(), ct);
// true  — файл существовал и удалён
// false — файла нет. Ошибка после повторов передаётся вызывающему коду.
```

## Передача через Access

Встроенный TempFolder копирует файл средствами ОС во временный файл рядом с назначением
и публикует его переименованием. Имена `.sa-<32 шестнадцатеричные цифры>.tmp` зарезервированы.
Отмена проверяется до публикации. Сам системный вызов копирования может завершиться позже.
Перенос выполняется одним переименованием на одном томе. При переходе между томами
или отсутствии системной поддержки операция завершается ошибкой. Для `CreateOnly`
переименование запрещает замену на уровне ОС.

Проверяются пути, ссылки, размер и время изменения источника. Проверка и публикация
согласованы с записями библиотеки внутри процесса. Используйте приватный корень без
внешних писателей. Замена файла с теми же размером и временем изменения неразличима.

[Пример с FileId и лимитами](../Sa.HybridFileStorage/Registration-ru.md)
