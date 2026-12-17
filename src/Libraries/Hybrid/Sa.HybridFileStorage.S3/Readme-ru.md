# Sa.HybridFileStorage.S3

**Русский** | [English](Readme.md)

Провайдер S3-совместимого облачного хранилища для `Sa.HybridFileStorage`. Использует `Sa.Data.S3` клиент с автосозданием бакета, автоопределением MIME-типов и SigV4 подписью.

---

## Содержание

- [Обзор](#обзор)
- [Формат File ID](#формат-file-id)
- [Установка](#установка)
- [Быстрый старт](#быстрый-старт)
  - [Регистрация](#регистрация)
  - [Конвейер опций](#конвейер-опций)
- [Примеры CRUD](#примеры-crud)
- [Справочник настроек](#справочник-настроек)
- [Зависимости](#зависимости)

---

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

---

## Формат File ID

```
s3://{basket}/{tenantId}/{fileName}
```

**Примеры:**
- `s3://uploads/42/document.pdf`
- `s3://media/7/video.mp4`
- `s3://share/100/data.bin`

---

## Установка

```powershell
dotnet add package Sa.HybridFileStorage.S3
```

---

## Быстрый старт

### Регистрация

Хранилище создаёт `AddSaS3FileStorage` — публичного конструктора нет. Каждый вызов регистрирует
одно хранилище со своим именованным экземпляром опций и своим keyed bucket-клиентом:

```csharp
using Microsoft.Extensions.Hosting;
using Sa.HybridFileStorage.Domain;
using Sa.HybridFileStorage.S3;

var builder = Host.CreateApplicationBuilder(args);

builder.Services.AddSaS3FileStorage(o => o.Options(ob => ob.Configure(x =>
{
    x.Endpoint = "http://localhost:9000";
    x.AccessKey = "ROOTUSER";
    x.SecretKey = "ChangeMe123";
    x.Bucket = "mybucket";
    x.Basket = "uploads";
    x.Region = "us-east-1";
})));

var host = builder.Build();

// Каждый вызов добавляет один IFileStorage; этот резолв возвращает зарегистрированный.
// Если S3-хранилищ несколько, берите GetServices<IFileStorage>() или отдайте упорядочивание
// гибридному контейнеру.
var storage = host.Services.GetRequiredService<IFileStorage>();
```

### Конвейер опций

`AddSaS3FileStorage` принимает стандартный колбэк опций, поэтому конфигурация идёт через
`Configure` / `PostConfigure` / `Validate` как у любого другого типа опций:

```csharp
using Sa.HybridFileStorage.S3;

builder.Services.AddSaS3FileStorage(o => o.Options(ob => ob.Configure(x =>
{
    x.Endpoint = "http://localhost:9000";
    x.AccessKey = "ROOTUSER";
    x.SecretKey = "ChangeMe123";
    x.Bucket = "mybucket";
    x.Basket = "uploads";
})));

// AddSaS3FileStorage автоматически регистрирует именованный IS3BucketClient под именем регистрации
```

Настройки транспорта здесь не вложенный объект: `TotalRequestTimeout`, `ConnectionPoolLifetime`
и `HandlerLifetime` — свойства того же экземпляра опций, из которого строится bucket-клиент.

### Из секции конфигурации

```csharp
// appsettings.json:
// { "S3FileStorage": { "Endpoint": "http://localhost:9000", "AccessKey": "…", "SecretKey": "…", "Bucket": "mybucket", "Basket": "uploads" } }
builder.Services.AddSaS3FileStorage(b => b.FromConfiguration("S3FileStorage"));
```

Секция привязывается в фиксированном слоте **первой**, поэтому `Configure` из `Options(...)`
имеет последнее слово. Действия `Options(...)` воспроизводятся после собственных `PostConfigure`
и `Validate` регистрации, так что ваши проверки дополняют встроенные, а не заменяют их.

---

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
await storage.DownloadAsync(result.FileId, async (stream, token) =>
{
    downloaded = await stream.ReadAllBytesAsync(token);
}, ct);
```

### Скачивание на диск

```csharp
await using var destination = new FileStream(@"C:\output\downloaded.pdf", FileMode.Create);
await storage.DownloadAsync(result.FileId, async (source, token) =>
    await source.CopyToAsync(destination, 1024 * 1024, token),  // 1 MB буфер
    ct);
```

### Получение метаданных

```csharp
var metadata = await storage.GetMetadataAsync(result.FileId, ct);
if (metadata != null)
{
    Console.WriteLine($"Корзина: {metadata.Basket}");       // uploads
    Console.WriteLine($"Тенант: {metadata.TenantId}");       // 42
    Console.WriteLine($"Имя: {metadata.FileName}");          // document.pdf
    Console.WriteLine($"Тип: {metadata.StorageType}");       // s3
}
```

### Удаление

```csharp
bool deleted = await storage.DeleteAsync(result.FileId, ct);
// Возвращает true для любого принимаемого fileId — S3 игнорирует отсутствие объектов.
// Установите CheckFileExistsOnDelete = true, чтобы перед DELETE отправлялся HEAD и отсутствующий файл возвращал false.
```

---

## Справочник настроек

### S3FileStorageOptions

| Свойство | Описание | По умолчанию |
|----------|----------|-------------|
| `Endpoint` | URL S3-совместимого эндпоинта | *(обязательно)* |
| `AccessKey` | Ключ доступа | *(обязательно)* |
| `SecretKey` | Секретный ключ | *(обязательно)* |
| `Bucket` | Имя целевого бакета | *(обязательно)* |
| `Basket` | Префикс области/контейнера внутри бакета | `"share"` |
| `Region` | Регион AWS для SigV4 подписи | `"eu-central-1"` |
| `StorageType` | Префикс схемы в File ID | `"s3"` |
| `IsReadOnly` | Запрет операций записи/удаления | `false` |
| `CheckFileExistsOnDelete` | Делать HEAD перед DELETE, чтобы отсутствующий файл возвращал `false`; требует `s3:GetObject` и добавляет лишний запрос | `false` |
| `TotalRequestTimeout` | Таймаут одного запроса | `180 сек` |
| `ConnectionPoolLifetime` | Время жизни пула соединений | `15 мин` |
| `HandlerLifetime` | Время жизни handler'а HttpClient | `∞` (бесконечность) |
| `Service`, `UseHttp2` | Имя сервиса для SigV4 / принудительный HTTP/2 | `"s3"` / `false` |

`S3FileStorageOptions` — один изменяемый тип, обслуживаемый конвейером опций. Настройки
подключения и транспорта он наследует от `S3BucketClientSetupOptions` — того самого типа, из
которого строится bucket-клиент. Второй копии и ручной проекции нет — именно так `UseHttp2`
раньше можно было настроить и при этом никогда не применить.

### Валидация опций

Сначала значения нормализуются (`PostConfigure`), затем проверяются. `ValidateOnStart()`
превращает неверную конфигурацию в `OptionsValidationException` на старте хоста, а не в голый
`UriFormatException` посреди первой загрузки:

| Свойство | Требование |
|----------|------------|
| `Endpoint` | абсолютный `http(s)`-URL, не пустой |
| `AccessKey`, `SecretKey`, `Bucket` | не null и не пустые |
| `StorageType` | не длиннее 10 символов, без `:`, `/` и `\` (становится схемой file ID) |
| `Basket` | 3-63 символа, начинается с буквы или `_`, без разделителя пути |
| `TotalRequestTimeout`, `ConnectionPoolLifetime` | положительные |
| `HandlerLifetime` | положительное либо `Timeout.InfiniteTimeSpan` |

Те же проверки остаются доступными и вне DI:

```csharp
options.Validate(); // бросает DataAnnotations.ValidationException с именем виновной опции
```

### Одна регистрация на коллекцию сервисов

Второй вызов `AddSaS3FileStorage` бросает `InvalidOperationException`. Провайдер владеет
безымянным экземпляром опций: второй вызов зарегистрировал бы поверх него ещё один
`IFileStorage`, и оба `Configure`-колбэка применились бы — storage молча работал бы со
слитыми настройками.

Креденшелы или целевой бакет меняются правкой единственной регистрации, а не добавлением
второй.

---


## Зависимости

| Пакет | Назначение |
|-------|-----------|
| `Sa.Data.S3` | S3 клиент (`IS3BucketClient`, `S3BucketClient`) |
| `Sa` | Общие утилиты (`MimeTypeMap`) |

Метод расширения `AddSaS3FileStorage` автоматически регистрирует `IS3BucketClient` под именем регистрации — через ту же внутреннюю HTTP-обвязку (пул, resilience, время жизни handler'а), которую использует публичный `AddSaS3BucketClient(name, ...)`.

---

## Лицензия

MIT
