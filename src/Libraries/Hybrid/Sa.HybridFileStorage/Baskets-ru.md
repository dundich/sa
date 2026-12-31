# Маршрутизация файлов и разбор ID

[← Sa.HybridFileStorage](Readme-ru.md) · [English](Baskets.md)

## Логический адрес

`FilePath` — неизменяемая структура с полями `Basket`, `TenantId` и `Path`. Сохраняйте компоненты
по отдельности или используйте каноническую строку `корзина/тенант/путь`. Адрес не даёт прав доступа.
При привязке к хранилищу проверяется тенант. Каждое чтение заново ищет текущий файл.

```csharp
var address = new FilePath("documents", 42, "reports/2026/report.pdf");
var file = storage.File(address);
string saved = file.Address.ToString(); // documents/42/reports/2026/report.pdf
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
