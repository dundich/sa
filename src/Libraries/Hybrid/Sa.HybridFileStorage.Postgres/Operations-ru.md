# Чтение и запись потоков

[← Sa.HybridFileStorage.Postgres](Readme-ru.md) · [English](Operations.md)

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
pg://{basket}/{tenantId}/{fileName}
```

**Примеры:**
- `pg://files/42/report.pdf`
- `pg://docs/7/invoice.csv`
- `pg://share/100/data.bin`

Загрузка и серверное копирование через `CopyToBasketAsync` используют один путь для
столбца `path`, расширения и `FileId`. Например, `/reports/x.txt` и `\reports\x.txt`
сохраняются как `reports/x.txt`. Файл можно сразу прочитать по возвращённому ID.
Провайдер отклоняет путь, который после нормализации пуст или совпадает с исходным файлом.

## Примеры CRUD

### Загрузка из Stream

```csharp
using var stream = new MemoryStream(Encoding.UTF8.GetBytes("Hello, Postgres!"));
var result = await storage.UploadAsync(
    new UploadFileInput { FileName = "hello.txt", TenantId = 42 },
    stream, ct);

Console.WriteLine(result.Id.ToString());
// pg://files/42/hello.txt
```

### Загрузка не-seekable потока

```csharp
await using var nonSeekable = CreateNonSeekableStream();

var result = await storage.UploadAsync(
    new UploadFileInput { FileName = "blob.dat", TenantId = 7 },
    nonSeekable, ct);
```

Npgsql нужна длина потока. До 1 МиБ хранится в памяти, при превышении порога
данные переносятся во временный файл, который удаляется при закрытии.
`MaxUploadSizeBytes` ограничивает полный объём. При превышении лимита операция
завершается с `InvalidOperationException`, строка не записывается.

### Просмотр папок

[Фильтры времени, индексы и версии файлов](Partitions-ru.md)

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

То же и до первой записи: таблица создаётся первой загрузкой или вызовом `EnsureAsync`, поэтому
чтение до этого отвечает «не найдено» — `DownloadAsync`/`DeleteAsync` возвращают `false`,
`GetMetadataAsync` — `null`, а не `42P01`.

### Удаление

```csharp
bool deleted = await storage.DeleteAsync(result.Id.ToString(), ct);
```

### Копирование и перенос между тенантами через Access

`await access.CopyToTenantAsync(fileId, 100, "documents", ct)` выполняет `INSERT … SELECT`
в одной БД под одной ролью без передачи содержимого через приложение. Требуются
`Read` на источнике и `Write` или `CreateOnly` на назначении.

`await access.MoveToTenantAsync(fileId, 100, "documents", ct)` сохраняет относительный путь.
В одной БД PostgreSQL удаление исходной строки и запись в назначение выполняются одной транзакцией.
Рекомендуется общий `IPgDataSource` или `NpgsqlDataSource`. Для разных пулов перед операцией
проверяются видимость транзакционной блокировки в этой БД и совпадение ролей.
[Пример, проверка прав и учёт лимитов](../Sa.HybridFileStorage/Registration-ru.md#копирование-и-перенос-postgresql-через-access).
