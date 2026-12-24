# Загрузка, чтение и копирование файлов

[← Sa.HybridFileStorage](Readme-ru.md) · [English](Operations.md)

## Файлы и папки

```csharp
var docs = storage.GetBasket("documents").ForTenant(42);
var archive = storage.GetBasket("archive").ForTenant(42);
var reports = docs.Folder("reports");
var file = reports.File("annual.pdf");

var upload = await file.UploadAsync(source, ct);
FileId id = upload.Id;
var info = await file.GetInfoAsync(ct);
await file.DownloadAsync(destination, ct);

var copy = await file.CopyToAsync(archive, ct);
var moved = await file.MoveToAsync(docs.File("sent/annual.pdf"), ct);

var sent = docs.Folder("sent");
IReadOnlyList<FileId> ids = await sent.ListAsync(ct);
var options = new BatchOptions { MaxDegreeOfParallelism = 4 };
var result = await sent.CopyToAsync(archive.Folder("2026"), options, ct);
result.ThrowIfHasErrors();
```

Ссылку можно создать до загрузки. У неё есть свойства `Basket` и `Path`.
`docs.Folder()` обозначает корень арендатора, а `reports.Folder("2026")` — вложенную папку.
`FileBasket` также принимает путь напрямую в `UploadAsync`, `DownloadAsync`, `GetInfoAsync`,
`ExistsAsync` и `DeleteAsync`. Пути относительные, без пустых сегментов, `.` и `..`.

Ссылка всегда указывает на тот же путь. После переноса старый путь может снова
занять другой файл. Для работы по ключу сохраните `upload.Id` или вызовите
`await file.ResolveAsync(ct)` до переноса. При отсутствии файла `ExistsAsync` возвращает
`false`, а чтение, удаление и `ResolveAsync` выбрасывают `FileNotFoundException`.
При нескольких совпадениях, например разных днях загрузки PostgreSQL, выберите
ключ из `ListAsync` и работайте через `storage` по `FileId`.

Передайте корзину в `CopyToAsync` или `MoveToAsync`, чтобы сохранить весь путь.
Для переименования передайте ссылку на целевой файл. Обе корзины должны принадлежать
одному экземпляру хранилища. Методы папки сохраняют структуру вложенных путей.
Для одного файла передавайте `IProgress<int>` перед `ct`, для папки — `BatchOptions`.

## Корзина, идентификатор и чтение

```csharp
var docs = storage.GetBasket("documents").ForTenant(42);
var file = await docs.UploadAsync("2024/report.txt", source, ct);
var info = await storage.GetInfoAsync(file.Id, ct);
await storage.DownloadToAsync(file.Id, destination, ct);
string text = await storage.ReadAllTextAsync(file.Id, 1024 * 1024, ct);

var input = new UploadFileInput
{
    TenantId = 42, FileName = "copy.txt", Failover = FailoverMode.OnTransientError
};
await storage.UploadFromFactoryAsync("documents", input,
    _ => ValueTask.FromResult<Stream>(File.OpenRead(path)), ct);
```

По умолчанию действует `MultiTenant`. Для изоляции запросов настройте [тенантов](Registration-ru.md#тенанты) через `StrictMultiTenant` и `ITenantContext`.
Для разбора сохранённого ключа без ввода-вывода используйте `FileId.Parse(key)`.
По умолчанию только схема `pg` содержит метку времени. Для другой схемы PostgreSQL
передайте `FileIdFormat.WithTimestamp`. В именах S3 и файловой системы каталог `2024/` сохраняется.

В версии 0.23 файловый провайдер открывает файл при запросе метаданных, S3 выполняет HEAD.
Если файла нет, `TryGetInfoAsync` возвращает null, `ExistsAsync` и `TryDownloadToAsync` возвращают false.
При отсутствии файла `GetInfoAsync` и `DownloadToAsync` выбрасывают `FileNotFoundException`.
Размер `Length` может быть неизвестен. После начала обработки потока callback повторно не вызывается.
`DownloadToFileAsync` создаёт новый файл, при сбое возможна неполная запись.
`ReadAllBytesAsync` и `ReadAllTextAsync` выбрасывают `IOException` при превышении лимита байтов.

Для неперематываемого источника используйте `UploadFromFactoryAsync`. Каждая попытка получает
отдельный поток, который освобождает библиотека. Переданный напрямую поток остаётся у вызывающего кода.
`Disabled` останавливает загрузку при первой ошибке провайдера. `OnTransientError` допускает повтор
при таймауте, временной ошибке БД, сетевом сбое HTTP или статусе 408, 429, 5xx.
По умолчанию действует `OnAnyError`. Отмена вызывающим кодом прерывает операцию.

### Запись и перемещение

`UploadFileInput.Mode` по умолчанию равен `Overwrite`. Политика папки может запретить перезапись.
`CreateUnique` один раз добавляет случайный суффикс перед расширением.
`CreateNew` проверяет уникальность ключа внутри одного провайдера и отключает повтор при ошибке.
InMemory и PostgreSQL поддерживают этот режим. Файловая система и S3 выбрасывают
`NotSupportedException` до чтения потока. Поддержку можно проверить через `storage.Capabilities.HasFlag(StorageCapabilities.CreateNew)`.
Для PostgreSQL в ключ входит день загрузки по UTC. В S3 можно задать `ContentType`.

`CopyAsync(id, basket, ct)` сохраняет арендатора и имя файла. `MoveAsync` копирует файл
и затем удаляет источник. Запись в целевую корзину может заменить существующий файл.
Операция неатомарна. Исключите конкурентную запись и используйте однозначный источник.
Проверяйте `SourceDeleted` в результате. При исключении удаления, включая отмену,
данные уже записанной копии доступны через `exception.Data["Destination"]`.

## Копирование и перенос с прогрессом

```csharp
var docs = storage.GetBasket("documents").ForTenant(42);
var archive = storage.GetBasket("archive").ForTenant(42);
var progress = new Progress<int>(percent => Console.WriteLine($"{percent}%"));

var copy = await docs.CopyAsync("drafts/report.pdf", "published/report.pdf", progress, ct);
var move = await docs.MoveAsync("published/report.pdf", "sent/report.pdf", progress, ct);

var options = new BatchOptions
{
    MaxDegreeOfParallelism = 4,
    Progress = new Progress<BatchOperationProgress>(p =>
        Console.WriteLine($"{p.PercentComplete:F1}% ({p.Completed}/{p.Total})  errors {p.Failed}"))
};

var batch = await docs.CopyFolderAsync("drafts", "review", options, ct);
batch.ThrowIfHasErrors();
var moved = await docs.MoveFolderAsync("review", archive, "2026", options, ct);
moved.ThrowIfHasErrors();
```

Для одного файла `IProgress<int>` получает целые проценты по прочитанным байтам.
Для пустого файла или неизвестной длины доступны 0 и 100. Последние 100% приходят
после успешной записи, а при переносе — после подтверждения удаления источника.

Для папки и списка `PercentComplete` показывает долю обработанных файлов, включая ошибки.
При ранней остановке процент может остаться ниже 100. Пустая папка даёт пустой результат без событий.
`Progress<T>` доставляет уведомления асинхронно. Итог операции определяйте по результату `await`.

`docs.ListAsync("drafts", ct)` возвращает список ключей с учётом вложенных папок.
Для готового списка используйте `storage.CopyAsync(ids, "archive", options, ct)`
или `storage.MoveAsync(ids, "archive", options, ct)`. Оба метода сохраняют имя и арендатора.
Путь задаётся относительно корня арендатора. Для корня передайте `""`.
Перед обработкой папки библиотека собирает ключи в памяти, проверяет пересечение папок
и совпадение имён без учёта регистра. При нескольких версиях одного пути выберите
конкретный `FileId`. Если удалить источник не удалось, ищите записанную копию
в `error.Exception.Data["Destination"]` у элемента `Failed`.

Для операций по пути все провайдеры исходной корзины должны поддерживать
`IFileBrowser` и `StorageCapabilities.List`. Встроенные провайдеры поддерживают оба.
В S3 для обхода папок нужны права на перечисление ключей. Файловая система пропускает ссылки
и недоступные каталоги по правилам `ITempFolder`.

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

Console.WriteLine($"Загружено: {result.Id}");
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
bool found = await storage.TryDownloadAsync(result.Id, async (stream, token) =>
{
    using var reader = new StreamReader(stream, Encoding.UTF8);
    string content = await reader.ReadToEndAsync(token);
    Console.WriteLine(content);
}, ct);

// Копирование в другой поток
using var destination = new FileStream(@"C:\output\copy.pdf", FileMode.Create);
await storage.DownloadAsync(result.Id, async (source, token) =>
    await source.CopyToAsync(destination, 81920, token),
    ct);
```

### Удаление

```csharp
bool deleted = await storage.TryDeleteAsync(result.Id, ct);
if (deleted)
    Console.WriteLine("Файл удалён.");
else
    Console.WriteLine("Файл не найден.");
```

### Получение метаданных

```csharp
var metadata = await storage.TryGetInfoAsync(result.Id, ct);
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
    fileId: FileId.Parse("fs://documents/42/report.pdf"),
    basket: "archive",
    ct: ct);

// Кастомизация метаданных при копировании
var renamed = await storage.CopyToBasketAsync(
    fileId: FileId.Parse("fs://documents/42/report.pdf"),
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
        FileId.Parse("fs://documents/1/a.pdf"),
        FileId.Parse("fs://documents/2/b.pdf"),
        FileId.Parse("s3://uploads/3/c.pdf"),
    ],
    basket: "archive",
    options: new BatchOptions
    {
        MaxDegreeOfParallelism = 8,
        ContinueOnError = true,
        OperationTimeout = TimeSpan.FromSeconds(30),
        Progress = new Progress<BatchOperationProgress>(p =>
        {
            Console.WriteLine($"{p.PercentComplete:F1}% {p.Completed}/{p.Total} — OK:{p.Succeeded} Fail:{p.Failed}");
        })
    },
    ct: ct);

foreach (var ok in batchResult.Succeeded)
    Console.WriteLine($"Скопировано: {ok.Id}");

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
