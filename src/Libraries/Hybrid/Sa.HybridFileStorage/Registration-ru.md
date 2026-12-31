# Подключение провайдеров через DI

[← Sa.HybridFileStorage](Readme-ru.md) · [English](Registration.md)

## Быстрый старт

### Регистрация (Generic Host)

Вызовите `AddSaHybridFileStorage` один раз. Методы `AddSa…FileStorage` можно вызывать
до него, внутри builder и после. Порядок вызовов задаёт порядок переключения по умолчанию.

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

Console.WriteLine(result.Id);  // mem://share/42/hello.txt

// 4. Скачивание — поток отдаётся вашему колбэку, гибридный слой его не буферизует.
bool wasFound = await storage.TryDownloadAsync(result.Id, async (fileStream, token) =>
{
    using var reader = new StreamReader(fileStream, Encoding.UTF8);
    Console.WriteLine(await reader.ReadToEndAsync(token));   // Hello, HybridFileStorage!
}, ct);

// 5. Удаление — это запись, поэтому read-only провайдеры пропускаются.
bool deleted = await storage.TryDeleteAsync(result.Id, ct);
```

По умолчанию действует `MultiTenant`. Для изоляции запросов настройте [тенантов](Registration-ru.md#тенанты) через `StrictMultiTenant` и `ITenantContext`.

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

## Свой провайдер

В 0.23 изменён контракт `IFileStorage`. Реализуйте `DownloadAsync(FilePath, …)`,
`DeleteAsync(FilePath, …)` и `GetPathMetadataAsync(FilePath, …)`. Строковые методы обслуживают
точные ключи. Для записи через ссылку используйте `UploadFileInput.Address`, для обычного
ввода или нового уникального имени проверяйте `FileName`. Сохраняйте имена корзины и типа
провайдера неизменными после регистрации, поскольку Hybrid кеширует маршруты.

Для прямого поиска реализуйте `IFileBrowser.ResolveAsync(FilePath, bool, CancellationToken)`.
Возвращайте `null` при отсутствии, выбрасывайте исключение при неоднозначности. При чтении
приложите сведения об истечении срока. Для обычных ключей без временной метки используйте
`new StorageCandidate(FileId.FromPath(this, address))`. Реализация по умолчанию вызывает
старые строковые методы поиска, которые могут создавать подстроки.

Реализуйте `IFileStorage` из `Sa.HybridFileStorage.Domain`. В этом примере классы хранилищ,
клиент и настройки определены приложением. Для каждой регистрации выберите один способ подключения.

```csharp
using Microsoft.Extensions.DependencyInjection;
using Sa.HybridFileStorage;
using Sa.HybridFileStorage.Domain;

services.AddSaFileStorage<ArchiveStorage>();
services.AddSaHybridFileStorage(h => h
    .AddStorage<BlobStorage, BlobOptions>(o => o.Basket = "docs")
    .AddStorage("backup", sp => new BackupStorage(sp.GetRequiredService<BackupClient>()))
    .AddSaInMemoryFileStorage());
```

- `AddStorage<TStorage>()` получает зависимости конструктора из DI. Провайдер живёт как singleton даже при scoped-фасаде. Используйте потокобезопасные зависимости без привязки к запросу.
- Для `AddStorage<TStorage, TOptions>(configure)` нужен класс настроек с публичным конструктором без параметров. Каждый вызов создаёт отдельные именованные настройки. Конструктор хранилища получает сам `TOptions` и остальные зависимости из DI.
- Фабрика `AddStorage(sp => new MyStorage(...))` создаёт экземпляр, которым владеет DI. Не возвращайте уже принадлежащий DI объект. Необязательный ключ уникален для всех провайдеров, включая FileSystem и Postgres. В обычном режиме `GetRequiredKeyedService<IFileStorage>("backup")` возвращает тот же экземпляр, который один раз входит в цепочку. Для провайдера с ключом, реализующего `IDisposable` или `IAsyncDisposable`, безымянная регистрация возвращает обёртку `IFileStorage`. Дополнительные интерфейсы доступны по ключу и внутри Hybrid.
- У всех этих перегрузок есть эквивалент `services.AddSaFileStorage(...)`. Для своего пакета можно обернуть регистрацию вместе с зависимостями в `h.ConfigureServices(s => s.AddMyStorage(...))`. При необходимости проверьте ключ через `s.IsSaFileStorageRegistered(key)` до регистрации зависимостей.
- Прямой `AddSingleton<IFileStorage, MyStorage>()` допустим до фасада. После включения изоляции такая регистрация останется публичной и не попадёт в защищённую цепочку. Используйте `AddSaFileStorage` для любого порядка.
- `ConfigureStorage((sp, c) => c.AddStorage(instance))` добавляет готовый объект после всех DI-провайдеров. Его освобождает владелец. Если задан `OrderTypes` или `OrderBasketTypes`, включите в список `StorageType` нового провайдера.

## Контракты провайдера

Для базового CRUD достаточно `Sa.HybridFileStorage.Domain.IFileStorage`. Дополнительные
интерфейсы находятся в `Sa.HybridFileStorage.Providers`. Они не требуют отдельной
регистрации в DI. Hybrid проверяет возможности самого экземпляра. Указывайте фактические
операции в `Capabilities` с учётом режима чтения и конфигурации бэкенда.

| Интерфейс | Назначение | InMemory | FileSystem | S3 | Postgres |
|---|---|:---:|:---:|:---:|:---:|
| `IRangeSource` | Чтение диапазона байтов | ✓ | ✓ | ✓ | ✓ |
| `INativeTransfer` | Копирование или перенос внутри бэкенда | ✓ | ✓ | ✓ | ✓ |
| `IAccessTransfer` | Перенос и копирование в сессии Access | — | ✓ | ✓ | ✓ |
| `IConditionalSourceDelete` | Отдельное удаление проверенной версии после копирования | — | — | ✓ | — |
| `IStorageCounter` | Точный подсчёт без перечисления | ✓ | — | — | ✓ |
| `IFileBrowser.ResolveAsync` | Поиск по пути | ✓ | ✓ | ✓ | ✓ |
| `IVersionedStorage` | Условное удаление и расширенные параметры записи | — | — | — | ✓ |
| `ITenantPartitions` | Управление партициями и статистика тенанта | — | — | — | ✓ |

### Чтение и поиск

Для прямого чтения реализуйте `IRangeSource` и добавьте флаг `StorageCapabilities.RangeRead`.
В примере `OpenReadAsync` открывает поток с поддержкой позиционирования. Передайте
колбэку полный размер файла, если он известен. При смещении за концом файла верните пустой поток.

```csharp
using Sa.HybridFileStorage;
using Sa.HybridFileStorage.Providers;

// Inside a provider implementing IRangeSource
public async Task ReadRangeAsync(FileId id, long offset, long length,
    Func<Stream, long?, CancellationToken, Task> consume, CancellationToken ct)
{
    await using var source = await OpenReadAsync(id, ct);
    source.Position = Math.Min(offset, source.Length);
    using var window = ProviderStreams.LimitRead(source, length, ct);
    await consume(window, source.Length, ct);
}
```

`LimitRead` оставляет исходный поток открытым. Для временного буфера используйте
`await using var staged = ProviderStreams.OpenTemporary();` — файл удалится при закрытии.
При загрузке `input.ResolveContentType()` выбирает явный MIME-тип, затем тип по расширению
и в последнюю очередь `application/octet-stream`.

При перечислении через `IFileBrowser` применяйте `scan.MatchesPath` до загрузки метаданных.
Группировать дочерние папки заранее можно только при `scan.GroupFolders`. При
`scan.OmitDetails` достаточно ключа. `scan.Query.NeedsMetadata` учитывает фильтры.
Отметьте неполные метаданные через `new StorageCandidate(id, info) { CanEnrich = true }`.
Hybrid применяет пагинацию после проверки видимости. Если точный подсчёт невозможен,
верните `null` из `CountAsync`, чтобы Hybrid перечислил записи.

### Копирование и перенос

- Возвращайте `null` из `INativeTransfer.TryTransferAsync` только до любых изменений.
  После начала записи выбрасывайте исключение при ошибке. Устанавливайте `AtomicMove`
  только при атомарном переносе с проверкой источника. `CopyOnly` поручает удаление Hybrid.
- Для подтверждённого конфликта назначения используйте `throw StorageConflict.AlreadyExists();`.
  Только такой конфликт допускает `Skip` и `Rename`. Изменение источника и сбои транспорта
  должны оставаться ошибками.
- В `IAccessTransfer` проверьте ожидаемую версию источника и условия записи назначения.
  Вызовите `guard.Check()` непосредственно перед фиксацией. Если проверка выбросила исключение,
  прервите операцию. Не сохраняйте колбэки после возврата. `guard.Progress` получает суммарное число байтов.
  Только копирование может вернуть `null` до записи для перехода к потоковой передаче.
- При `guard.Move` выполните атомарный перенос либо реализуйте `IConditionalSourceDelete`.
  Во втором случае сначала выполните только копирование. Hybrid отдельно проверит право удаления
  и вызовет `DeleteOriginalAsync`. Удаляйте только неизменившуюся версию.

## Ключевые возможности

- ✅ **Единый API** — Один интерфейс `IHybridFileStorage` для всех провайдеров
- ✅ **Изоляция Basket/Tenant** — Многопользовательская поддержка со scoped контейнерами
- ✅ **Failover** — Автоматическое переключение провайдера при отказе бэкенда
- ✅ **Потоковая передача** — Эффективная работа с памятью через `Stream`
- ✅ **Native AOT готово** — Полная совместимость с .NET 10 Native AOT
- ✅ **Пакетные операции** — Массовая обработка файлов с настраиваемым параллелизмом
- ✅ **Перехватчики (Interceptors)** — Хуки жизненного цикла загрузки/скачивания/удаления
- ✅ **Режим «только чтение»** — Защита от случайных модификаций

## Тенанты

Выберите один режим в единственном вызове `AddSaHybridFileStorage`.

| Настройка | Как выбирается тенант | Время жизни фасада |
|---|---|---|
| `b.UseTenancy(TenantMode.SingleTenant, tenantId: 42)` | Один фиксированный ID, по умолчанию 0 | Singleton |
| `b.UseTenancy(TenantMode.MultiTenant)` | Явный выбор через `storage.ForTenant(42).GetBasket("docs")`, `basket.ForTenant(42)`, `UploadFileInput.TenantId` или `FileId`. Без выбора используется 0 | Singleton |
| `b.UseTenancy(TenantMode.StrictMultiTenant)` | Текущий `ITenantContext.TenantId` из DI | Scoped |

Для совместимости без настройки действует `MultiTenant`. В этом режиме приложение само проверяет право выбрать тенанта.
В режимах `SingleTenant` и `StrictMultiTenant` загрузка с пропущенным `TenantId` получает ID фасада.
Явное значение 0 тоже проверяется. Чужой ID вызывает `UnauthorizedAccessException`, в том числе
в методах `Try`, при выборе корзины и смене назначения копии. В пакете ошибка попадает в `Failed`.

### Контекст запроса

```csharp
services.AddSaInMemoryFileStorage(new InMemoryFileStorageOptions { Basket = "docs" });
services.AddScoped<ITenantContext, RequestTenant>();
services.AddSaHybridFileStorage(b => b.UseTenancy(TenantMode.StrictMultiTenant));
```

`RequestTenant` — реализация `ITenantContext` в приложении. Возвращайте неотрицательный ID
из проверенного контекста пользователя. При отсутствии идентификатора выбрасывайте исключение.
Значение 0 соответствует реальному тенанту. При первом разрешении хранилища в scope библиотека
запоминает ID. Смена ID в том же scope блокирует дальнейшие обращения. Без зарегистрированного
контекста разрешить строгий фасад нельзя. Для фоновых задач создавайте отдельный scope на тенанта.

В строгом режиме все четыре прикладных интерфейса разделяют один экземпляр на scope.
Не сохраняйте его, корзины или ссылки между запросами. Провайдеры и перехватчики общие.
Работа с `FileId` сохраняется, например `await storage.GetInfoAsync(id, ct)`.

### Сессии Access

Доступ через фабрику по умолчанию выключен. Для включения замените регистрацию
фасада выше следующим блоком. Контекст тенанта и провайдеры остаются зарегистрированными.
Классы политик и аудита реализует приложение.

```csharp
services.AddScoped<IStorageAuthorization, AccessPolicy>();
services.AddScoped<IStorageAudit, AuditSink>();
services.AddScoped<IStorageAccessRevocationAuthorization, RevocationPolicy>();
services.AddSaHybridFileStorage(b => b
    .UseTenancy(TenantMode.StrictMultiTenant)
    .EnableAccess(sessionTtl: TimeSpan.FromMinutes(5)));
```

Фабрика доступна в DI-scope. Получить `IStorageAccess` напрямую через DI нельзя.
Фабрика фиксирует правила и лимиты до первой проверки. Для каждого правила приложение
реализует `IStorageAuthorization.AuthorizeAsync(rule, limits, ct)` и сверяет личность,
тенанта, корзину, папку, расширения, все права и эффективные лимиты. Один отказ блокирует
весь запрос. Повтор одного и того же пути в одной корзине и у одного тенанта запрещён.
Изменение запроса после вызова не расширяет доступ.

Для переноса папки между тенантами в корзине `documents` достаточно следующих прав.

```csharp
using static Sa.HybridFileStorage.StoragePermissions;
```

```csharp
var factory = scope.ServiceProvider.GetRequiredService<IStorageAccessFactory>();
await using var access = await factory.CreateAsync(
    new StorageAccessRequest()
        .ForTenant(42, Read | List | Delete)
        .ForTenant(100, Write),
    ct);

var sessionId = access.SessionId;
var expiresAt = access.ExpiresAt;
var source = access.ForTenant(42).GetBasket("documents").Folder("reports");
var target = access.ForTenant(100).GetBasket("documents").Folder("reports");
var options = new BatchOptions { MaxDegreeOfParallelism = 4 };
var result = await source.MoveToAsync(target, options, ct);
result.ThrowIfHasErrors();
```

| Операция | Источник | Назначение |
|---|---|---|
| Чтение, метаданные, поиск по пути | `Read` | — |
| Перечисление папки | `List` | — |
| Запись | — | `Write` |
| Удаление | `Delete` | — |
| Копирование файла | `Read` | `Write` |
| Перенос файла | `Read + Delete` | `Write` |
| Копирование или перенос папки | Те же права плюс `List` | `Write` |

Для ключа тенанта 42 доступны `await access.CopyToTenantAsync(id, 100, "documents", ct)`
и `await access.MoveToTenantAsync(id, 100, "documents", ct)`. В пакетах права проверяются
для каждого файла. Список ключей уже известен, поэтому `List` для него не требуется.
Права разных тенантов не объединяются. У остальных тенантов доступа нет.
По умолчанию `access.GetBasket` и загрузка без ID выбирают первого тенанта запроса.
Для нескольких тенантов указывайте нужного явно.

### Копирование и перенос через Access в S3 и FS

Для S3 в примере включены обе [условные операции](../Sa.HybridFileStorage.S3/Registration-ru.md).
Для [файловой системы](../Sa.HybridFileStorage.FileSystem/Operations-ru.md) замените обе схемы на `fs://`.
Для одного копирования достаточно `Read` на источнике.

```csharp
using static Sa.HybridFileStorage.StoragePermissions;

await using var access = await factory.CreateAsync(
    new StorageAccessRequest()
        .ForTenant(42, Read | Delete, "documents", "reports", [".pdf"])
        .ForTenant(100, CreateOnly, "documents", "reports", [".pdf"])
        .WithLimits(maxTotalReadBytes: 64L << 20, maxOperations: 2), ct);

var a = FileId.Parse("s3://documents/42/reports/a.pdf");
var b = FileId.Parse("s3://documents/42/reports/b.pdf");
var copy = await access.CopyToTenantAsync(a, 100, "documents", ct);
var move = await access.MoveToTenantAsync(b, 100, "documents", ct);
FileId destination = move.Destination.Id;
```

Один файл расходует одну операцию. Перед передачей резервируется его размер. После публикации
размер добавляется в оба счётчика, даже если последующее удаление в S3 не удалось.
Проверяются ограничения источника и назначения. Ссылки и пакеты используют тот же маршрут.
Нужны однозначные провайдеры без потоковых перехватчиков. При неоднозначном назначении
или перехватчиках нативный перенос отклоняется. Для разных типов провайдеров или разных
S3-эндпоинтов остаётся обычная потоковая передача. Для обязательного атомарного переноса
используйте `TransferOptions.RequireUnchangedSource`.

### Копирование и перенос PostgreSQL через Access

Для копирования достаточно `Read` на источнике. В одной БД под одной ролью PostgreSQL
выполняет `INSERT … SELECT`. Приложение получает метаданные, содержимое файла остаётся в БД.
Копия сохраняет путь, JSON и Content-Type. Срок хранения задаёт корзина назначения.

Обычный фасад в `StrictMultiTenant` остаётся привязан к `ITenantContext`.
Фабрика запрашивает у политики приложения разрешение на каждое правило отдельно.
Для известного ключа достаточно двух правил.

```csharp
using static Sa.HybridFileStorage.StoragePermissions;

var id = FileId.Parse("pg://documents/42/reports/report.pdf");
await using var access = await factory.CreateAsync(
    new StorageAccessRequest()
        .ForTenant(42, Read, "documents", "reports", [".pdf"], 10_485_760)
        .ForTenant(100, CreateOnly, "archive", "reports", [".pdf"], 10_485_760)
        .WithLimits(maxTotalReadBytes: 10_485_760, maxOperations: 1), ct);

var copied = await access.CopyToTenantAsync(id, 100, "archive", ct);
FileId destination = copied.Id;
```

Для переноса в этом примере замените `Read` на `Read | Delete` и вызовите
`var moved = await access.MoveToTenantAsync(id, 100, "archive", ct);` Новый ключ доступен через `moved.Destination.Id`.

Путь сохраняется. `Write` разрешает заменить назначение, а `CreateOnly` отклоняет конфликт.
При переносе между корзинами одной БД под одной ролью удаление и вставка идут в одной
транзакции. SQL сверяет версию и размер источника. До фиксации проверяются отмена,
срок сессии и блокировки тенантов. Конфликт или отказ приводит к откату изменений файла.
Первая запись может отдельно подготовить пустую партицию. Отмена после фиксации не отменяет
выполненный перенос. При потере связи во время COMMIT проверьте оба ключа перед повтором.

Лимиты размеров действуют на обе стороны. Сессия резервирует полный размер файла.
После подтверждённого копирования или переноса размер добавляется к `BytesRead` и `BytesWritten`,
хотя данные остаются внутри БД. При откате резерв освобождается, попытка расходует
одну операцию. Для папки или пакета каждый файл имеет собственную транзакцию.

Копирование использует обычный потоковый путь с проверками Access при разных БД или ролях,
неоднозначном маршруте, потоковых перехватчиках или специальных параметрах записи
(явные атрибуты, изменение Content-Type, `CreateUnique`). Ошибка SQL не вызывает повторную
запись через поток. Для одного файла прогресс SQL-копирования меняется с 0 до 100 после фиксации.

Общий пул не требует проверки идентичности БД. Для разных пулов провайдер проверяет
видимость транзакционной блокировки в той же БД и совпадение ролей. Требуются свободные
соединения с обеих сторон. При переносе разные БД, несовпадающие роли, неоднозначное назначение
или потоковые перехватчики на таком маршруте приводят к отказу без перехода
к копированию с отдельным удалением. Для других типов хранилищ используйте
`RequireUnchangedSource = true` с `TransferOptions`, если требуется гарантия атомарности.

### Правила папок и статистика

Используйте `using static Sa.HybridFileStorage.StoragePermissions;`. В этом примере
агент может читать отчёты и создавать новые результаты. Для повторного запуска
выберите свободное имя в `generated`.

```csharp
var factory = scope.ServiceProvider.GetRequiredService<IStorageAccessFactory>();
await using var access = await factory.CreateAsync(
    new StorageAccessRequest()
        .ForTenant(42, ReadOnly, "documents", "reports",
            extensions: [".pdf", ".docx", ".txt"], maxFileBytes: 10 * 1024 * 1024)
        .ForTenant(42, CreateOnly, "documents", "generated",
            extensions: [".json", ".md"], maxFileBytes: 2 * 1024 * 1024)
        .WithLimits(maxTotalReadBytes: 50 * 1024 * 1024, maxOperations: 100)
        .WithTtl(TimeSpan.FromMinutes(3)), ct);

var docs = access.ForTenant(42).GetBasket("documents");
await foreach (var file in docs.Folder("reports").EnumerateEntriesAsync(ct))
    Console.WriteLine(file.Name);
var id = await docs.File("reports/summary.txt").ResolveAsync(ct);
var text = await access.ReadAllTextAsync(id, 10 * 1024 * 1024, ct);
using var content = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(text));
await docs.File("generated/summary.md").UploadAsync(content, ct);

var usage = access.Usage;
Console.WriteLine($"{usage.BytesRead} / {usage.BytesWritten} / {usage.OperationCount} / {usage.RemainingTtl}");
```

Правило без корзины охватывает все корзины тенанта, без папки — всю выбранную корзину.
Папка включает подпапки. Действует одно наиболее конкретное правило целиком.
Имена путей сравниваются с учётом регистра, последнее расширение — без учёта.
`ReadOnly` даёт `Read | List`. Список требует доступа к запрошенной папке и скрывает
файлы без `List` или с запрещённым расширением. При лимите размера список скрывает файлы
с превышением лимита или неизвестной длиной. Те же проверки выполняются для `FileId`.
Провайдеры с меткой времени в ключе должны объявить `IdFormat = FileIdFormat.WithTimestamp`.

Везде, где достаточно `Write`, можно выдать `CreateOnly` для атомарного создания.
Для этого в цепочке корзины должен быть один провайдер с `StorageCapabilities.CreateNew`.
Память, PostgreSQL и встроенная FS поддерживают этот режим. Для S3 нужен
`SupportsConditionalWrites`. Неподдерживаемые и неоднозначные маршруты отклоняются.
При копировании и переносе проверяются оба правила, включая размер и расширение назначения.

Каждое обращение к `access.Usage` возвращает новый снимок для всей сессии.

- `OperationCount` учитывает начатые операции после проверки прав, включая ошибки и промахи.
  Копирование или перенос одного файла расходует одну операцию. Для папки добавляется
  одно перечисление плюс операция на каждый допущенный файл. Внутренние шаги не учитываются повторно.
- `BytesRead` показывает байты, прочитанные через поток, и размер файлов, опубликованных нативным способом.
  Перед чтением резервируется место для всего файла. Неиспользованная часть возвращается
  после обработчика. Конкурирующий запрос может получить отказ, пока действует резерв.
- `BytesWritten` учитывает байты, прочитанные провайдером при успешной записи, включая нативное копирование и перенос.
- `RemainingTtl` равен `null` без таймера и нулю после завершения сессии с таймером.
  Снимок доступен после закрытия.

Превышение лимита вызывает `UnauthorizedAccessException`. При ограничении размера записи
или чтении потока неизвестной длины с лимитом библиотека сначала проверяет содержимое
во временном файле, удаляемом при закрытии. Обеспечьте место и приватность временного каталога.
Поток чтения действует только внутри обработчика, перемотка и запись отключены.
Сессия не возвращает физические пути и прямые ссылки загрузки.

### TTL и досрочный отзыв

При `EnableAccess()` без `WithTtl` срок не ограничен. Параметр `sessionTtl` задаёт верхнюю границу и срок по умолчанию. Из двух сроков выбирается меньший. Отсчёт начинается после авторизации,
диапазон от 1 мс до 4 294 967 294 мс. Срок задаёт приложение, используется `TimeProvider` из DI.
Передайте `SessionId` в доверенный контур управления. В другом scope того же приложения
можно досрочно закрыть сессию.

```csharp
var revoker = controlScope.ServiceProvider
    .GetRequiredService<IStorageAccessRevoker>();
bool revoked = await revoker.RevokeAsync(sessionId, ct);
```

Для отзыва нужна отдельная политика `CanRevokeAsync`. Проверка выполняется до поиска
сессии. Без разрешения возникает `UnauthorizedAccessException`, неизвестная или закрытая
сессия возвращает `false`. Права на файлы сами по себе не дают права на отзыв.

Истечение TTL, отзыв, `DisposeAsync` и завершение исходного scope закрывают сессию.
Повторное использование её корзин, ссылок и операций по `FileId` вызывает
`ObjectDisposedException`. Сам ключ остаётся пригоден для другого разрешённого контекста.
Уже запущенные операции получают отмену через `CancellationToken`. Провайдеры и
пользовательские обработчики должны соблюдать токен. Отзыв не откатывает записанные
файлы и не гарантирует остановку ввода-вывода, игнорирующего отмену.

Реестр сессий локален для корневого DI-контейнера. В кластере направляйте команду
в процесс-владелец либо доставляйте её всем экземплярам через доверенный канал.
Автоматического межпроцессного отзыва нет.

### Аудит и границы доступа

Обязательный `IStorageAudit.Record` получает решения политики, результаты операций,
отказы и одно событие закрытия с `EndReason` (`Disposed`, `Expired`, `Revoked`, `ScopeEnded`).
Связывайте события по `SessionId`. Добавляйте время и проверенную личность в приёмнике.
Он должен быть потокобезопасным и не выбрасывать исключения, включая вызовы из таймера.

`SingleTenant`, `StrictMultiTenant` и включение фабрики закрывают свойство `Storages`
и публичные регистрации `IFileStorage`, включая именованные. Для своих
провайдеров используйте `AddSaFileStorage`. Доступ к инфраструктурным клиентам, учётным данным
и конфигурации DI оставляйте доверенному коду. В режиме `MultiTenant` обычный фасад
по-прежнему разрешает явный выбор тенанта. Для изоляции запросов используйте строгий режим.

## Управление тенантами

`EnableTenantManagement()` включает `ITenantStorageManager` с отдельной проверкой
`ITenantStorageAuthorization` и аудитом `IStorageAudit`. Для всех провайдеров доступны
статистика физических файлов и локальная приостановка доступа к корзине тенанта.
[Ограничения, отзыв сессий и пример управления партициями](../Sa.HybridFileStorage.Postgres/Partitions-ru.md).

### Один логин PostgreSQL для всех запросов

Приложение аутентифицирует пользователя и проверяет его членство в выбранном тенанте.
Реализация `ITenantContext` возвращает проверенный идентификатор в пределах одного DI-scope.
При отсутствии пользователя или разрешённого тенанта она должна отказать в доступе.

```csharp
services.AddScoped<ITenantContext, RequestTenantContext>();
services.AddSaHybridFileStorage(b => b.UseTenancy(TenantMode.StrictMultiTenant));
```

`RequestTenantContext` реализует приложение. Значение из URL или заголовка само по себе
не подтверждает членство. В режиме `MultiTenant` по умолчанию вызывающий код выбирает тенанта.
В режиме `StrictMultiTenant` фасад отклоняет несовпадающий `FileId`. Если нужны разные
полномочия внутри тенанта, выдавайте пользователю операции только через сессию Access.
Обычный фасад не проверяет правила сессии. Разрешение сессии определяет `IStorageAuthorization`,
управление тенантами отдельно проверяет `ITenantStorageAuthorization`.

Провайдер ограничивает SQL по tenant_id. Он не включает RLS и не передаёт в PostgreSQL
личность конечного пользователя. Прямой доступ к пулу соединений обходит проверки Hybrid.
