# Маршрутизация файлов и разбор ID

[← Sa.HybridFileStorage](Readme-ru.md) · [English](Baskets.md)

## Концепция виртуальных папок (корзин)

**Sa.HybridFileStorage** работает с концепцией **виртуальных папок** — они называются **корзины (baskets)**. Корзина — это логический строковый контейнер, лежащий поверх физических бэкендов хранения. С точки зрения приложения вы работаете с простыми именами папок: `"черновик"`, `"документы"`, `"архив"`. За каждым именем корзины скрывается провайдер хранения (или список провайдеров), организующих данные по-разному.

### Как корзины маппятся на хранилища

Каждая корзина поддерживается одним или несколькими провайдерами `IFileStorage`. Одно и то же имя корзины может обслуживаться разными физическими системами, а несколько провайдеров можно комбинировать для отказоустойчивости или многоуровневого хранения:

| Имя корзины | Физический бэкенд | Организация данных | Пример File ID |
|-------------|-------------------|--------------------|----------------|
| `черновик` | **Файловая система** (`fs://`) | Обычная древовидная структура на диске | `fs://черновик/42/заметки.txt` |
| `документы` | **PostgreSQL** (`pg://`) | Реляционная таблица с дата-партиционированием | `pg://документы/42/1751347200/договор.pdf` |
| `архив` | **S3 / MinIO** (`s3://`) | Облачный бакет с плоским пространством имён | `s3://архив/42/старый-отчёт.zip` |

За каждой корзиной может скрываться **одно хранилище или список хранилищ** — гибридный слой прозрачно управляет failover. Вам не нужно знать, какая физическая система хранит ваш файл — вы ссылаетесь на него только через File ID.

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

После настройки все CRUD-операции работают с именами корзин, а не спецификой провайдеров:

```csharp
// Загрузка в виртуальную папку "черновик" — автоматически уходит на файловую систему
var result = await storage.UploadAsync("черновик", input, stream, ct);
// File ID: fs://черновик/42/мои-заметки.txt

// Скачивание из "документы" — маршрутизируется в PostgreSQL прозрачно
await storage.DownloadAsync(result.FileId, processStream, ct);

// Копирование из "черновик" в "архив" — беспрепятственно пересекает границу FS → S3
await storage.CopyToBasketAsync(result.FileId, "архив", ct: ct);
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
| **PostgreSQL** | `pg://files/12/1751347200/photo.jpg` | `{basket}/{tenantId}/{unixTimestamp}/{fileName}` |

> **Примечание:** PostgreSQL включает Unix-таймстамп в пути, потому что партиционирует по дате. Другие провайды таймстамп не включают.

### Парсинг File ID

Используйте статический утилитный класс `FileIdParser`:

```csharp
if (FileIdParser.TryParse("pg://files/42/1751347200/report.pdf", out var basket, out var tenantId, out var timestamp, out var fileName))
{
    Console.WriteLine($"Basket={basket}, Tenant={tenantId}, TS={timestamp}, Name={fileName}");
    // Basket=files, Tenant=42, TS=1751347200, Name=report.pdf
}

// Без формата раскладка угадывается: числовой второй сегмент читается как timestamp Postgres.
// Указывайте раскладку провайдера — иначе путь с числовым каталогом
// (`fs://documents/100/2024/report.pdf`) потеряет каталог в `fileName`.
if (FileIdParser.TryParse(
    "fs://documents/100/2024/report.pdf",
    FileIdFormat.WithoutTimestamp,
    out _, out var tenantId, out _, out var fullName))
{
    Console.WriteLine($"Tenant={tenantId}, Name={fullName}");   // Tenant=100, Name=2024/report.pdf
}
```
