# Чтение и запись потоков

[← Sa.HybridFileStorage.Postgres](Readme-ru.md) · [English](Operations.md)

## Формат File ID

```
pg://{basket}/{tenantId}/{unixTimestamp}/{fileName}
```

**Примеры:**
- `pg://files/42/1751347200/report.pdf`
- `pg://docs/7/1751347200/invoice.csv`
- `pg://share/100/1751347200/data.bin`

> Таймстамп — это Unix-секунды полуночи UTC даты загрузки. Он определяет, к какой партиции относится строка.

## Примеры CRUD

### Загрузка из Stream

```csharp
using var stream = new MemoryStream(Encoding.UTF8.GetBytes("Hello, Postgres!"));
var result = await storage.UploadAsync(
    new UploadFileInput { FileName = "hello.txt", TenantId = 42 },
    stream, ct);

Console.WriteLine(result.Id.ToString());
// pg://files/42/1751347200/hello.txt
// (timestamp = полуночь UTC сегодняшнего дня в Unix-секундах)
```

### Загрузка не-seekable потока

```csharp
// Не-seekable потоки автоматически буферизуются во внутреннем пуле буфера
await using var nonSeekable = CreateNonSeekableStream();

var result = await storage.UploadAsync(
    new UploadFileInput { FileName = "blob.dat", TenantId = 7 },
    nonSeekable, ct);

// Внутренне: скопирован → буферизован → upsert → буфер перезапущен
```

> Поток целиком буферизуется в памяти перед записью (Npgsql нужна длина заранее). Задайте
> `MaxUploadSizeBytes`, чтобы ограничить это выделение — слишком большая загрузка отклоняется
> `InvalidOperationException`, строка не пишется.

### Скачивание в память

```csharp
byte[]? downloaded = default;
await storage.DownloadAsync(result.Id.ToString(), async (stream, token) =>
{
    downloaded = await stream.ReadAllBytesAsync(token);
}, ct);
```

### Прямая обработка при скачивании

```csharp
await storage.DownloadAsync(result.Id.ToString(), async (stream, token) =>
{
    // Обрабатываем поток напрямую — без промежуточной буферизации
    using var reader = new BinaryReader(stream);
    while (reader.ReadByte() is byte b)
    {
        // ...
    }
}, ct);
```

### Получение метаданных

```csharp
var metadata = await storage.GetMetadataAsync(result.Id.ToString(), ct);
if (metadata != null)
{
    Console.WriteLine($"Корзина: {metadata.Basket}");       // files
    Console.WriteLine($"Тенант: {metadata.TenantId}");       // 42
    Console.WriteLine($"Имя: {metadata.FileName}");          // hello.txt
    Console.WriteLine($"Тип: {metadata.StorageType}");       // pg
}
```

`null` означает, что строки нет (удалена или файл никогда не загружался): значения читаются из
таблицы, а не восстанавливаются из File ID. Парсируемый ID сам по себе файлом не является.

То же и до первой записи: таблица создаётся первой загрузкой или расписанием миграции, поэтому
чтение до этого отвечает «не найдено» — `DownloadAsync`/`DeleteAsync` возвращают `false`,
`GetMetadataAsync` — `null`, а не `42P01`.

### Удаление

```csharp
bool deleted = await storage.DeleteAsync(result.Id.ToString(), ct);
// Парсит tenantId и timestamp из File ID для таргетированного DELETE
```
