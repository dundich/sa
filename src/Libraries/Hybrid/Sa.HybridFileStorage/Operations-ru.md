# Загрузка, чтение и копирование файлов

[← Sa.HybridFileStorage](Readme-ru.md) · [English](Operations.md)

## Файлы и папки

```csharp
var docs = storage.GetBasket("documents").ForTenant(42);
var archive = storage.GetBasket("archive").ForTenant(42);
var reports = docs.Folder("reports");
var file = reports.File("annual.pdf");

await file.UploadAsync(source, ct);
FilePath address = file.Address;
var info = await file.GetInfoAsync(ct);
await storage.File(address).DownloadAsync(destination, ct);

var copy = await file.CopyToAsync(archive, ct);
var moved = await file.MoveToAsync(docs.File("sent/annual.pdf"), ct);

var sent = docs.Folder("sent");
IAsyncEnumerable<FileId> ids = sent.ListAsync(ct);
var options = new BatchOptions { MaxDegreeOfParallelism = 4 };
var result = await sent.CopyToAsync(archive.Folder("2026"), options, ct);
result.ThrowIfHasErrors();
```

Ссылку можно создать до загрузки. У неё есть свойства `Basket` и `Path`.
`docs.Folder()` обозначает корень арендатора, а `reports.Folder("2026")` — вложенную папку.
`FileBasket` также принимает путь напрямую в `UploadAsync`, `DownloadAsync`, `GetInfoAsync`,
`ExistsAsync` и `DeleteAsync`. Пути относительные, без пустых сегментов, `.` и `..`.

Ссылка всегда указывает на тот же путь. После переноса старый путь может снова
занять другой файл. Для работы по ключу сохраните `StorageResult.Id` или вызовите
`await file.ResolveAsync(ct)` до переноса. При отсутствии файла `ExistsAsync` возвращает
`false`, а чтение, удаление и `ResolveAsync` выбрасывают `FileNotFoundException`.
При нескольких совпадениях, выберите
ключ из `SearchStreamAsync` и работайте через `storage` по `FileId`.

Передайте корзину в `CopyToAsync` или `MoveToAsync`, чтобы сохранить весь путь.
Для переименования передайте ссылку на целевой файл. Обе корзины должны принадлежать
одному экземпляру хранилища. Методы папки сохраняют структуру вложенных путей.
Для одного файла передавайте `IProgress<int>` перед `ct`, для папки — `BatchOptions`.

## Подсказка для поиска и срок хранения

Для прямого доступа используйте `StorageResult.Id`. При загрузке, копировании и перемещении провайдер
может также вернуть `Locator`, `ExpiresAt` и `MetadataExpiresAt` для файла назначения.
Все три поля необязательны. Передавайте подсказку обратно без изменений.

```csharp
var id = await docs.File("sent/annual.pdf").ResolveAsync(ct);
var copy = await storage.CopyAsync(id, "archive", ct);
var hints = new DownloadOptions { Locator = copy.Locator };
await storage.DownloadToAsync(copy.Id, hints, destination, ct);
var current = await storage.GetInfoAsync(copy.Id, hints, ct);
```

Формат `FileLocator.Key`, `DataPartition` и `MetadataPartition` определяет провайдер.
При поддержке `IFileLocatorSource` он проверяет принадлежность файла и актуальность версии.
Если подсказка устарела или не поддерживается, поиск продолжится по тому же `FileId`.
Для условных операций используйте ETag.

Если провайдер подтвердил истечение срока данных и сохранил метаданные, `GetInfoAsync` вернёт
`IsExpired = true`, а `ExistsAsync` и `TryDownloadAsync` вернут false. Строгое чтение и копирование
выбросят `FileExpiredException`, наследника `FileNotFoundException` со сроком `ExpiresAt` в UTC.
После удаления метаданных действуют обычные правила для отсутствующего файла.
Само наступление даты плановой очистки не означает, что данные уже недоступны.

## Потоковый перенос и копирование

Применяйте `CopyStreamAsync` и `MoveStreamAsync` для больших папок. Первый результат
доступен по завершении одного файла. Общий список ключей и результатов не создаётся.
Для выбранных ключей используйте `storage.CopyStreamAsync(ids, "archive", options, ct)`
или `MoveStreamAsync`, где `ids` имеет тип `IAsyncEnumerable<FileId>`.

```csharp
var source = storage.GetBasket("documents").Folder("reports");
var target = storage.GetBasket("archive").Folder("2026");
var options = new TransferOptions
{
    MaxDegreeOfParallelism = 4,
    BufferCapacity = 16,
    OperationTimeout = TimeSpan.FromMinutes(2),
    ConflictPolicy = ConflictPolicy.Overwrite,
    Progress = new Progress<TransferProgress>(p =>
        Console.WriteLine($"{p.CompletedFiles} files, {p.BytesPerSecond:F0} B/s, {p.Percent:F1}%"))
};

await foreach (var item in source.CopyStreamAsync(target, options, ct))
{
    if (item.Error != null) Console.WriteLine($"{item.FileId} {item.Error.Message}");
    else if (!item.Skipped) Console.WriteLine(item.Destination!.Id);
}
```

Результаты приходят по мере завершения. До `MaxDegreeOfParallelism` файлов обрабатываются
параллельно, до `BufferCapacity` результатов ожидают потребителя. При `break` отменяются
и дожидаются завершения фоновые операции. Уже записанные файлы сохраняются. Остановка
при первой ошибке (`ContinueOnError = false`) допускает завершение начатых операций.
Ошибки отдельных файлов доступны в `Error`. Ошибки перечисления и отмена прерывают поток.

Для проверки уникальности имён до первой записи вызовите
`await source.CopyToAsync(target, options, ct)` или `MoveToAsync`. Этот режим собирает
ключи и результаты в памяти. В потоке повторяющиеся имена обрабатываются независимо.
При параллельной перезаписи порядок победителей не гарантирован.

`Summary.Total` учитывает весь вход, `Processed` — завершённые попытки, `Skipped` —
пропуски по политике и незапущенные задания. `BytesTransferred` в сводке
`TransferOptions` учитывает успешные передачи. Для старых `BatchOptions` байты не измеряются.
Скорость прогресса усредняется за операцию, интервал уведомлений по умолчанию 250 мс.
В потоке до окончания общее число и процент могут быть неизвестны. Для нативной операции
байты отражают логический размер файла и учитываются после ответа провайдера.

### Файл, диапазон и защита источника

```csharp
var file = source.File("annual.pdf");
FileId key = await file.ResolveAsync(ct);
await file.DownloadRangeAsync(0, 4096, output, ct);
await storage.DownloadRangeAsync(key, 4096, 4096, output, ct);

TransferResult copy = await storage.CopyAsync(key, "archive", options, ct);
var strict = options with { RequireUnchangedSource = true, ConflictPolicy = ConflictPolicy.Fail };
TransferResult moved = await file.MoveToAsync(target.File("signed.pdf"), strict, ct);
```

Смещение в байтах начинается с нуля. Чтение останавливается на границе диапазона или
в конце файла. Поток назначения остаётся открытым. Access проверяет лимит всего файла.
Нативное чтение расходует только байты диапазона. Для перехватчиков и провайдеров без
поддержки диапазона применяется обычное чтение. В этом режиме возможны дополнительные
затраты на пропуск начала и проверку полного размера.

| Политика | При совпадении ключа назначения |
|---|---|
| `Overwrite` | Перезапись по правилам назначения, значение по умолчанию |
| `Fail` | Ошибка без перезаписи |
| `Skip` | `Skipped = true`, источник сохранён |
| `Rename` | Одна повторная попытка с уникальным суффиксом |

Последние три режима требуют единственного провайдера с атомарным `CreateNew`
(InMemory, PostgreSQL, FS или S3 с условной записью). Access `CreateOnly` сохраняет запрет
перезаписи при любом выборе. При неподдерживаемой гарантии вызывается `NotSupportedException`.

Нативный путь требует однозначного маршрута без перехватчиков. См. [права и примеры для Access](Registration-ru.md).
InMemory переиспользует неизменяемые байты. PostgreSQL выполняет копирование или перенос
в одной транзакции в пределах одного экземпляра источника данных. Файловая система использует
промежуточный файл для копирования. В Access перенос FS выполняется переименованием на одном томе.
S3 через Access использует CopyObject на одном эндпоинте, для файлов больше 5 ГиБ — multipart copy с ETag.
Обычный перенос S3 удаляет источник отдельной операцией.

`RequireUnchangedSource = true` допускает перенос только при атомарной работе с источником
(InMemory, совместимые маршруты PostgreSQL и переименование FS через Access). В других случаях отказ происходит до записи.
Обычный перенос требует исключить конкурентную запись. Если после записи удаление не удалось,
ключ назначения можно получить через `exception.Data["Destination"]` как `StorageResult`.

## Потоковый просмотр папок

Все методы перечисления работают через `IAsyncEnumerable`. Начало чтения откладывается
до первого шага `await foreach`. Передайте токен отмены или завершите цикл через `break`.

| Метод `FolderReference` | Результат |
|---|---|
| `EnumerateFilesAsync(ct)` | Файлы текущего уровня |
| `EnumerateFoldersAsync(ct)` | Непосредственные подпапки |
| `EnumerateEntriesAsync(ct)` | Файлы и подпапки текущего уровня |
| `SearchStreamAsync("*.pdf", ct)` | Файлы на любой глубине по маске имени |
| `EnumeratePagesAsync(query, ct)` | Страницы выбранного `FolderView`, по умолчанию `Entries` |
| `ListAsync(ct)` | Рекурсивный поток `FileId` |

```csharp
var reports = access.ForTenant(42).GetBasket("documents").Folder("reports");

await foreach (var entry in reports.EnumerateEntriesAsync(ct))
    Console.WriteLine($"{entry.Kind} {entry.Path} {entry.Length}");

await foreach (var entry in reports.SearchStreamAsync("*.pdf", ct))
    Console.WriteLine(entry.FileId);

var query = new FolderQuery
{
    View = FolderView.RecursiveFiles,
    Pattern = "*.pdf",
    MaxBytes = 10 * 1024 * 1024,
    PageSize = 25,
    IncludeTotalCount = false
};

var first = await reports.EnumeratePagesAsync(query, ct).FirstOrDefaultAsync(ct);
if (first?.ContinuationToken is { } token)
{
    var nextQuery = query with { ContinuationToken = token };
    var second = await reports.EnumeratePagesAsync(nextQuery, ct).FirstAsync(ct);
    foreach (var item in second.Items)
        Console.WriteLine($"{item.Path} {item.Length} {item.LastModifiedAt} {item.ETag}");
}
```

Вместо `access` можно использовать обычный `IHybridFileStorage`. Для явного сбора
ключей в список вызовите `await reports.ListAsync(ct).ToListAsync(ct)`. Пакетный перенос
и копирование папки сохраняют список ключей перед записью для проверки конфликтов и расчёта прогресса.

Первые четыре метода также принимают `FolderQuery` и сами выбирают глубину.
Маска `Pattern` сравнивается с именем без учёта регистра, поддерживаются `*` и `?`.
Границы `MinBytes` и `MaxBytes` включительны. `ModifiedFrom` включительно,
`ModifiedBefore` исключительно. `ContentType` сравнивается без учёта регистра.
Неизвестное значение не проходит фильтр. `Path` задаётся относительно корзины.
Каждая папка выводится один раз. У неё нет ключа и метаданных.
Разные ключи одного пути остаются отдельными файлами.

### Настройки и освобождение курсора

`MetadataLevel.Basic` используется по умолчанию. `None` скрывает метаданные после
фильтров и проверок Access, `Extended` разрешает дополнительные запросы.
Максимальный размер страницы по умолчанию 1000. Если продолжение не понадобится,
освободите его сразу после выхода из перечисления.

```csharp
services.AddSaHybridFileStorage(b => b.ConfigureCursors(new CursorOptions
{
    MaxPending = 64,
    MaxPageSize = 500,
    IdleTimeout = TimeSpan.FromMinutes(3)
}));

var query = new FolderQuery { Metadata = MetadataLevel.None, PageSize = 25 };
var first = await folder.EnumeratePagesAsync(query, ct).FirstOrDefaultAsync(ct);
if (first?.ContinuationToken is { } unused)
    await folder.ReleaseContinuationAsync(unused, ct);
```

### Страницы и продолжение

`PageSize` по умолчанию равен 100. `Offset` пропускает видимые совпадения при старте,
`Limit` ограничивает весь поток. Без `IncludeTotalCount` библиотека запрашивает страницу
и одну следующую видимую запись. Для последовательного чтения достаточно `await foreach`.
Чтобы вернуться позже, сохраните `FolderPage.ContinuationToken` и передайте его в
`FolderQuery` с исходными параметрами. В последней странице токен равен `null`.
`NextOffset` можно использовать для нового обхода с пропуском записей с начала.

Токен одноразовый. Переход к следующей странице в том же цикле тоже расходует его.
По умолчанию он действует две минуты с момента выдачи страницы, включая паузу в цикле. В одном
экземпляре фасада или сессии доступно до 128 ожидающих продолжений. Курсор хранится
только в памяти процесса. Используйте тот же экземпляр, тенанта, корзину, путь и запрос.
Изменение параметров, повторное применение, истечение срока или другой экземпляр дают
`InvalidOperationException`. После перезапуска процесса начните обход заново.
Данные могут меняться между страницами. Гарантия отсутствия пропусков и дублей
относится к неизменному набору ключей и неизменной цепочке провайдеров.

Сессия Access расходует одну операцию на каждый запущенный обход. Отдельный вызов
по токену считается новой операцией. Для имён нужен `List`, для метаданных дополнительно
`Read`. Отзыв и истечение TTL закрывают продолжения. Права, расширения и размер
проверяются до выдачи имён, формирования подпапок и подсчёта. При лимите размера
файл с неизвестной длиной скрыт.

`TotalCount` по умолчанию равен `null`. При `IncludeTotalCount = true` он учитывает все
видимые совпадения до `Offset` и `Limit`. При пустом результате в этом режиме выдаётся
одна пустая страница со счётчиком. Когда результат можно посчитать точно на стороне
одного провайдера, используется его счётчик. Для остальных запросов нужен отдельный
проход перед первой страницей. Продолжение сохраняет уже полученное значение.

### Как читают провайдеры

Порядок задаётся цепочкой провайдеров, затем самим провайдером. Курсор сохраняет
позицию, остаток порции, следующую видимую запись и имена уже выданных папок.

- InMemory ищет префикс в индексе ключей. Для рекурсивного обхода без фильтров
  количество определяется по границам диапазона.
- PostgreSQL читает до 256 строк за запрос и продолжает по ключу. SQL проверяет
  префикс, время создания и изменения, размер, глубину и поддерживаемые маски. Окончательное сравнение имени
  выполняет .NET. Для подпапок можно перейти за весь найденный префикс.
  Для совместимых запросов файлов работает `count(*)`. Между порциями соединение свободно.
- Файловая система использует порядок ОС. Курсор может удерживать дескриптор
  каталога до продолжения или истечения срока. Прямой просмотр без ограничений
  показывает и пустые каталоги. Метаданные получаются без открытия содержимого.
- S3 передаёт `max-keys` до 1000, использует `delimiter=/` и `CommonPrefixes` для
  прямого просмотра. Размер, время изменения и `ETag` приходят с LIST. По умолчанию
  тип выводится из расширения. `Metadata = MetadataLevel.Extended` или фильтр `ContentType`
  запрашивает заголовки через HEAD. Для клиентов без `IS3ObjectListing` доступен
  обычный обход ключей с отдельным получением метаданных.

При ограничениях Access, скрывающих часть дерева, видимость подпапки определяется
по первому разрешённому файлу. Редкая маска, отсутствие совпадений, проверка видимости
или поиск следующего совпадения могут потребовать просмотра вплоть до конца дерева.

Свой провайдер реализует `IFileBrowser.EnumerateAsync`. Используйте `StorageScan.TenantId`,
`Prefix`, `MatchesPath` и `FetchSize`. Возвращайте `StorageCandidate` с ключом и доступными
метаданными. Общий код применяет окно после проверки прав. Пропускать сырые ключи по `Offset` нельзя.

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
Все провайдеры сохраняют числовые каталоги. Для старых ключей PostgreSQL укажите `FileIdFormat.WithTimestamp`.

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
InMemory, PostgreSQL, встроенная FS и S3 с условной записью поддерживают этот режим. Остальные провайдеры выбрасывают
`NotSupportedException` до чтения потока. Поддержку можно проверить через `storage.Capabilities.HasFlag(StorageCapabilities.CreateNew)`.
В PostgreSQL и S3 можно задать `ContentType`.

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

`docs.ListAsync("drafts", ct)` возвращает поток ключей с учётом вложенных папок.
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
| `Total` | `int` | Всего входных элементов, включая пропущенные |
| `HasErrors` | `bool` | Были ли ошибки |
| `ThrowIfHasErrors()` | `void` | Выбрасывает `BatchOperationException<T>` при наличии ошибок |

### BatchOptions

| Свойство | Описание | По умолчанию |
|----------|----------|-------------|
| `MaxDegreeOfParallelism` | Одновременные операции | `4` |
| `ContinueOnError` | Продолжать после отдельных ошибок | `true` |
| `OperationTimeout` | Таймаут на операцию (`0` = бесконечно) | `0` |
| `Progress` | Отчётчик `IProgress<BatchOperationProgress>` | `null` |
