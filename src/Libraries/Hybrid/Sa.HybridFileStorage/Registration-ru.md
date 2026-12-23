# Подключение провайдеров через DI

[← Sa.HybridFileStorage](Readme-ru.md) · [English](Registration.md)

## Быстрый старт

### Регистрация (Generic Host)

Публичного конструктора «без DI» нет: гибридное хранилище создаёт
`AddSaHybridFileStorage`, и в цепочку failover попадает каждый `IFileStorage`,
зарегистрированный до этого вызова, — в порядке регистрации.

```csharp
using Microsoft.Extensions.Hosting;
using Sa.HybridFileStorage;
using Sa.HybridFileStorage.Domain;
using Sa.HybridFileStorage.FileSystem;
using Sa.HybridFileStorage.S3;
using System.Text;

var builder = Host.CreateApplicationBuilder(args);

// 1. Провайдеры регистрируют себя сами. Каждый вызов добавляет IFileStorage — а для файловой
//    системы ещё и собственный keyed temp folder. Несколько провайдеров (и корзин) уживаются.
builder.Services
    .AddSaInMemoryFileStorage()
    .AddSaFileSystemFileStorage("files", b => b
        .Options(ob => ob.Configure(x => x.Basket = "documents"))
        .TempFolder(tb => tb.Options(ob => ob.Configure(folder =>
            folder.RootPath = @"C:\data\files"))))
    .AddSaS3FileStorage(o => o.Options(ob => ob.Configure(x =>
    {
        x.Endpoint = "http://localhost:9000";
        x.AccessKey = "ROOTUSER";
        x.SecretKey = "ChangeMe123";
        x.Bucket = "mybucket";
        x.Basket = "uploads";
    })));

// 2. Собираем гибридный контейнер (один вызов; второй бросает). Логирующие перехватчики опциональны.
builder.Services.AddSaHybridFileStorage(cfg => cfg.AddLogging());

var host = builder.Build();
var storage = host.Services.GetRequiredService<IHybridFileStorage>();

// 3. Загрузка — уходит в первое записываемое хранилище корзины ("share" → in-memory).
using var stream = new MemoryStream("Hello, HybridFileStorage!"u8.ToArray());
var result = await storage.UploadAsync(
    basket: "share",
    input: new UploadFileInput { FileName = "hello.txt", TenantId = 42 },
    fileStream: stream,
    cancellationToken: ct);

Console.WriteLine(result.FileId);  // mem://share/42/hello.txt

// 4. Скачивание — поток отдаётся вашему колбэку, гибридный слой его не буферизует.
bool wasFound = await storage.DownloadAsync(result.FileId, async (fileStream, token) =>
{
    using var reader = new StreamReader(fileStream, Encoding.UTF8);
    Console.WriteLine(await reader.ReadToEndAsync(token));   // Hello, HybridFileStorage!
}, ct);

// 5. Удаление — это запись, поэтому read-only провайдеры пропускаются.
bool deleted = await storage.DeleteAsync(result.FileId, ct);
```

`IHybridFileStorage` — синглтон: внедряйте его в свои сервисы, а не резолвьте внутри
обработчиков. Регистрация живёт в одном месте: гибридный слой не аддитивен, повторный вызов
`AddSaHybridFileStorage` бросает исключение.

#### Минимальная регистрация DI

Для быстрых настроек каждый провайдер имеет собственный метод расширения:

```csharp
// Только In-Memory
builder.Services.AddSaInMemoryFileStorage();

// Только файловая система
builder.Services.AddSaFileSystemFileStorage("files", b => b
    .Options(ob => ob.Configure(x => x.Basket = "documents"))
    .TempFolder(tb => tb.Options(ob => ob.Configure(folder =>
        folder.RootPath = @"C:\data\files"))));

// Только S3
builder.Services.AddSaS3FileStorage(o => o.Options(ob => ob.Configure(x =>
{
    x.Endpoint = "http://localhost:9000";
    x.AccessKey = "ROOTUSER";
    x.SecretKey = "ChangeMe123";
    x.Bucket = "mybucket";
    x.Basket = "uploads";
})));

// Затем регистрируем гибридный слой
builder.Services.AddSaHybridFileStorage(cfg => cfg.AddLogging());
```

## Ключевые возможности

- ✅ **Единый API** — Один интерфейс `IHybridFileStorage` для всех провайдеров
- ✅ **Изоляция Basket/Tenant** — Многопользовательская поддержка со scoped контейнерами
- ✅ **Failover** — Автоматическое переключение провайдера при отказе бэкенда
- ✅ **Потоковая передача** — Эффективная работа с памятью через `Stream`
- ✅ **Native AOT готово** — Полная совместимость с .NET 10 Native AOT
- ✅ **Пакетные операции** — Массовая обработка файлов с настраиваемым параллелизмом
- ✅ **Перехватчики (Interceptors)** — Хуки жизненного цикла загрузки/скачивания/удаления
- ✅ **Режим «только чтение»** — Защита от случайных модификаций
