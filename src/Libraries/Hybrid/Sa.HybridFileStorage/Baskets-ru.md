# Маршрутизация файлов и разбор ID

[← Sa.HybridFileStorage](Readme-ru.md) · [English](Baskets.md)

## Логический адрес

`FilePath` — неизменяемая структура с полями `Basket`, `TenantId` и `Path`. Сохраняйте компоненты
по отдельности или используйте каноническую строку `корзина/тенант/путь`. Адрес не даёт прав доступа.
При привязке к хранилищу проверяется тенант. Каждое чтение заново ищет текущий файл.

```csharp
var address = new FilePath("documents", 42, "reports/2026/report.pdf");
var file = storage.File(address);
string saved = file.ToAddressString(); // documents/42/reports/2026/report.pdf
if (FilePath.TryParse(saved, out var parsed))
    await storage.File(parsed).DownloadAsync(destination, ct);
```

Номер тенанта — десятичное число от 0 до 2147483647 без знака и ведущих нулей. Для пустой корзины
получится `/0/file.txt`. Конструктор заменяет обратные слеши прямыми. При разборе допустимы только прямые.
Пустые сегменты пути, `.`, `..` и URI провайдера недопустимы. Для некорректной строки `Parse` выбрасывает
`FormatException`. Привязать `default(FilePath)` нельзя. В памяти передавайте `file.Address` напрямую,
чтобы избежать форматирования и повторного разбора.

Для поиска по пути все провайдеры корзины должны поддерживать перечисление файлов. При нескольких
совпадениях выберите `FileId` через `SearchStreamAsync` для прямого доступа. После переноса адрес меняется.
При перезаписи по тому же адресу может оказаться другое содержимое.

## Разбор строки без копирования

Для канонической строки `Parse` и успешный `TryParse` сохраняют исходную строку и индексы
её частей. `BasketSpan` и `PathSpan` дают доступ к символам без выделения подстрок.
Встроенное хранилище проверяет тенанта при привязке адреса.

```csharp
string key = "documents/42/reports/2026/report.pdf";
FilePath parsed = FilePath.Parse(key);
bool isReport = parsed.BasketSpan.SequenceEqual("documents")
    && parsed.PathSpan.StartsWith("reports/", StringComparison.Ordinal);

FileReference bound = storage.File(parsed);
string savedAgain = bound.ToAddressString();
System.Diagnostics.Debug.Assert(object.ReferenceEquals(key, savedAgain));
```

В стандартном режиме MultiTenant без сессии Access весь цикл от разбора до возврата ключа
занимает 0 Б в управляемой куче. `parsed.ToString()` и `bound.Address.ToString()` также возвращают
исходную строку. Она остаётся в памяти, пока используется адрес или ссылка. Для асинхронных
операций сохраняйте сам `FilePath`, а срезы получайте в месте использования.

Строковые свойства `parsed.Basket`, `parsed.Path`, `bound.Path` и получение `bound.Basket`
могут создавать подстроки при каждом обращении. Провайдеры по-прежнему получают строки при
вводе-выводе. Сторонние реализации `IHybridFileStorage` могут запрашивать их уже при привязке.
Срезы исключены из JSON. В нём остаются `Basket`, `TenantId` и `Path`.

### Замеры полного цикла

`storage.File(FilePath.Parse(key)).ToAddressString()` на .NET 10 x64 Release без ввода-вывода.
Глубина 4 соответствует `share/42/part1/part2/part3/report.pdf`. Для сравнения с версией,
которая копировала подстроки, сборки запускались поочерёдно семь раз. В таблице приведены
медианы семи запусков, в каждом взята медиана семи серий по 20 000 операций после прогрева.
Многоуровневая компиляция отключена. Время зависит от машины и её нагрузки.

| Глубина | Было, Б | Стало, Б | Было, нс | Стало, нс |
|---:|---:|---:|---:|---:|
| 1 | 144 | 0 | 311 | 203 |
| 2 | 160 | 0 | 442 | 223 |
| 4 | 208 | 0 | 541 | 288 |
| 8 | 304 | 0 | 753 | 472 |
| 16 | 528 | 0 | 1270 | 969 |

## Полный относительный путь или цепочка папок

`File` выбирает файл, а `Folder` — папку. Оба метода принимают строку с одним или несколькими
сегментами относительно текущей папки. Вызов `Folder` не создаёт каталог на диске.

```csharp
var docs = storage.GetBasket("documents").ForTenant(42);
var file = docs.File("reports/2026/report.pdf");
var year = docs.Folder("reports/2026");
var nested = docs.Folder("reports").Folder("2026");

await file.UploadAsync(source, ct);
await year.File("report.pdf").DownloadAsync(destination, ct);
await foreach (var entry in nested.EnumerateFilesAsync(ct))
    Console.WriteLine(entry.FileId);
```

Здесь `year == nested` и `file == nested.File("report.pdf")`. Если работаете с несколькими
файлами за год, сохраните `year` и вызывайте `year.File("имя.pdf")` для каждого файла.
Для одного известного файла достаточно первого вызова `docs.File(...)`.

## Аллокации и сравнение

`FileBasket`, `FolderReference` и `FileReference` — неизменяемые структуры. В режиме MultiTenant
без сессии Access цепочка хранит до четырёх нормализованных фрагментов пути в `InlineArray(4)`
без выделения памяти в куче. Один аргумент — один фрагмент, даже если в нём несколько имён.
Корень `Folder()` не занимает позицию. Перед добавлением пятого фрагмента четыре предыдущих
объединяются в одну строку. Это повторяется при каждом заполнении буфера.

```csharp
var docs = storage.GetBasket("documents").ForTenant(42);
var file = docs.Folder("reports").Folder("2026").File("report.pdf");

string relative = file.Path;                  // reports/2026/report.pdf
var same = docs.File(relative);

string key = file.ToAddressString();          // documents/42/reports/2026/report.pdf
FilePath address = FilePath.Parse(key);
var restored = storage.File(address);
```

Для ссылки, созданной через `docs.File(relative)`, свойство `Path` возвращает исходную
нормализованную строку. Для нескольких фрагментов каждый вызов `Path` или `Address` создаёт
строку относительного пути. При повторном использовании сохраните результат в переменной.
`ToAddressString()` собирает полный адрес из фрагментов за одно выделение памяти.
Если ссылка создана из разобранного ключа, метод сразу возвращает этот ключ.

Проверка каждого фрагмента выполняется сразу. Замена обратных слешей и удаление конечных
разделителей могут создавать строки. Сравнение и хеширование обходят фрагменты без сборки пути.
Операции ввода-вывода и проверка прав в сессии Access учитываются отдельно.

Для сравнения используйте `==` или `Equals`. Учитываются экземпляр хранилища, тенант,
имя корзины и путь с учётом регистра. В примере `file == same`. Для сравнения адресов
между разными экземплярами хранилища сравнивайте `file.Address`.
Получайте значения через API хранилища. Операции с неинициализированным значением
`default` вызывают `InvalidOperationException`. Для необязательной ссылки используйте
`FileReference?` и проверяйте `HasValue`.

### Пример замеров

.NET 10 x64, Release, готовая корзина, без ввода-вывода. Глубина включает имя файла.
На глубине 4 использовалось `Folder("part1").Folder("part2").Folder("part3").File("report.pdf")`.
Время — медиана трёх запусков по семь серий из 20 000 операций после прогрева с отключённой
многоуровневой компиляцией. Значения зависят от машины и длины имён.

| Глубина | Цепочка, Б | Цепочка и чтение Path, Б | Цепочка, нс | Цепочка и чтение Path, нс |
|---:|---:|---:|---:|---:|
| 1 | 0 | 0 | 78 | 78 |
| 2 | 0 | 56 | 141 | 206 |
| 4 | 0 | 80 | 304 | 351 |
| 8 | 176 | 304 | 758 | 811 |
| 16 | 504 | 744 | 1527 | 1800 |

На x64 буфер увеличил размер каждой структуры `FolderReference` и `FileReference` с 32 до 64 Б.
При многократном сравнении составных путей выгодно один раз получить `FilePath` и сравнивать его.

## Концепция виртуальных папок (корзин)

**Sa.HybridFileStorage** работает с концепцией **виртуальных папок** — они называются **корзины (baskets)**. Корзина — это логический строковый контейнер, лежащий поверх физических бэкендов хранения. С точки зрения приложения вы работаете с простыми именами папок: `"черновик"`, `"документы"`, `"архив"`. За каждым именем корзины скрывается провайдер хранения (или список провайдеров), организующих данные по-разному.

### Как корзины маппятся на хранилища

Каждая корзина поддерживается одним или несколькими провайдерами `IFileStorage`. Одно и то же имя корзины может обслуживаться разными физическими системами, а несколько провайдеров можно комбинировать для отказоустойчивости или многоуровневого хранения:

| Имя корзины | Физический бэкенд | Организация данных | Пример File ID |
|-------------|-------------------|--------------------|----------------|
| `черновик` | **Файловая система** (`fs://`) | Обычная древовидная структура на диске | `fs://черновик/42/заметки.txt` |
| `документы` | **PostgreSQL** (`pg://`) | Реляционная таблица с партициями по тенантам | `pg://документы/42/договор.pdf` |
| `архив` | **S3 / MinIO** (`s3://`) | Облачный бакет с плоским пространством имён | `s3://архив/42/старый-отчёт.zip` |

### Настройка маппинга корзин на бэкенды

Каждый провайдер привязан ровно к одной корзине, которая задаётся в его собственных опциях.
Каждый провайдер регистрирует себя собственным методом `Add...` и подхватывается контейнером
автоматически:

```csharp
// Корзина "черновик" → файловая система. Регистрирует собственный IFileStorage; корень и
// ввод-вывод живут на temp-folder с тем же именем.
builder.Services.AddSaFileSystemFileStorage("черновик", b => b
    .Options(ob => ob.Configure(x => x.Basket = "черновик"))
    .TempFolder(tb => tb.Options(ob => ob.Configure(folder =>
        folder.RootPath = @"C:\data\черновик"))));

// Корзина "документы" → PostgreSQL с авто-партиционированием. Общий data source берётся из
// AddNpgsqlDataSource(...), если хранилище не пришпилило собственный. Один ключ на хранилище,
// и каждое keyed-хранилище владеет своей таблицей (со своими расписаниями миграции и очистки).
builder.Services.AddSaPostgreSqlFileStorage("документы", b => b
    .Options(ob => ob.Configure(x =>
    {
        x.Basket = "документы";
        x.TableName = "documents_files";
    })));

// Корзина "архив" → S3 облачное хранилище. Вызов регистрирует и собственный bucket-клиент.
builder.Services.AddSaS3FileStorage(o => o.Options(ob => ob.Configure(x =>
{
    x.Endpoint = "http://minio:9000";
    x.AccessKey = "ROOTUSER";
    x.SecretKey = "ChangeMe123";
    x.Bucket = "company-archive";
    x.Basket = "архив";
})));

// Собираем гибридный контейнер один раз: он подхватывает все IFileStorage выше.
builder.Services.AddSaHybridFileStorage(cfg => cfg.AddLogging());
```

Каждый вызов `Add...` регистрирует одно хранилище, а контейнер собирает их все, поэтому до
единственного `AddSaHybridFileStorage` можно повесить несколько корзин (и несколько хранилищ
в одной корзине). `ConfigureStorage` нужен только для собственной реализации `IFileStorage`.

```csharp
var drafts = storage.GetBasket("черновик").ForTenant(42);
var archive = storage.GetBasket("архив").ForTenant(42);
var file = drafts.File("notes.txt");
await file.UploadAsync(stream, ct);
await file.DownloadAsync(destination, ct);
await file.CopyToAsync(archive, ct);
```

## Формат File ID

Все файлы идентифицируются через унифицированный URI-подобный формат:

```
{storageType}://{basket}/{tenantId}/{path}
```

Каждый провайдер добавляет свою глубину пути:

| Провайдер | Пример File ID | Структура пути |
|-----------|---------------|----------------|
| **In-Memory** | `mem://share/42/document.pdf` | `{basket}/{tenantId}/{fileName}` |
| **Файловая система** | `fs://documents/100/report.xlsx` | `{basket}/{tenantId}/{fileName}` |
| **S3** | `s3://uploads/7/invoice.csv` | `{basket}/{tenantId}/{fileName}` |
| **PostgreSQL** | `pg://files/12/photo.jpg` | `{basket}/{tenantId}/{fileName}` |


### Парсинг File ID

Используйте статический утилитный класс `FileIdParser`:

```csharp
if (FileIdParser.TryParse("pg://files/42/report.pdf", out var basket, out var tenantId, out var timestamp, out var fileName))
{
    Console.WriteLine($"Basket={basket}, Tenant={tenantId}, TS={timestamp}, Name={fileName}");
    // Basket=files, Tenant=42, TS=0, Name=report.pdf
}

if (FileIdParser.TryParse(
    "fs://documents/100/2024/report.pdf",
    FileIdFormat.WithoutTimestamp,
    out _, out tenantId, out _, out var fullName))
{
    Console.WriteLine($"Tenant={tenantId}, Name={fullName}");   // Tenant=100, Name=2024/report.pdf
}
```
