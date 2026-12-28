# Sa.HybridFileStorage.Postgres

[English](Readme.md)

Провайдер PostgreSQL для `Sa.HybridFileStorage`. По умолчанию хранит метаданные и `bytea` в одной партиции на тенанта. Для раздельных сроков данных и метаданных выберите `PartitionMode = FilePartitionMode.Indexed` в [настройках хранения](Partitions-ru.md).

Возьмите тестовую БД, в которой приложение может создавать таблицы. Проверьте запись и чтение одного файла до включения очистки.

## Установка

```powershell
dotnet add package Sa.HybridFileStorage.Postgres
```

## Быстрый старт

Регистрация **keyed**: каждый вызов принимает ключ регистрации, и каждый ключ даёт
независимое хранилище — со своими опциями (своим `TableName`, ретенцией и настройками
партиций), своим partitional-модулем и своим keyed `IFileStorage`. Тот же экземпляр
дополнительно регистрируется как *безымянный* `IFileStorage` — именно их hybrid-контейнер
собирает в failover-цепочку: несколько keyed-хранилищ перебираются в порядке регистрации,
и первый успех завершает операцию.

## С DI

```csharp
using Sa.HybridFileStorage.Postgres;

// Одно хранилище на ключ, каждое владеет своей таблицей.
builder.Services.AddSaPostgreSqlFileStorageChained("files", b => b
    .Options(ob => ob.Configure(o =>
    {
        o.TableName = "files";
        o.StorageType = "pg";
        o.Basket = "share";
        o.ExpireDays = 30;
        o.CleanupInterval = TimeSpan.FromMinutes(5);
    })))
    .AddDataSource(ds => ds
        .Options(ob => ob.Configure(o => o.ConnectionString =
            "Host=localhost;Database=mydb;Username=postgres;Password=password")));
```

**`TableName` обязателен и уникален.** У него нет значения по умолчанию: каждая регистрация
должна назвать свою таблицу, и две регистрации не могут объявить одну и ту же таблицу — они
обе запустили бы миграцию и очистку над одной физической таблицей, поэтому коллизия
отвергается на старте.

Если data source уже зарегистрирован чем-то другим, chained-перегрузка не нужна —
хранилище резолвит его автоматически (см. [Как подключиться к существующему NpgsqlDataSource](Registration-ru.md#как-подключиться-к-существующему-npgsqldatasource)):

```csharp
builder.Services.AddSaPostgreSqlFileStorage("binary", b => b
    .Options(ob => ob.Configure(o =>
    {
        o.TableName = "binary_data";
        o.SchemaName = "storage";
        o.Basket = "binary";
        o.PartitionByTenant = true;
    })));
```

Получить конкретное хранилище по ключу или отдать все в hybrid-pipeline:

```csharp
IFileStorage files  = sp.GetRequiredKeyedService<IFileStorage>("files");
IFileStorage binary = sp.GetRequiredKeyedService<IFileStorage>("binary");

// `sp.GetServices<IFileStorage>()` возвращает по одному экземпляру на регистрацию,
// в порядке регистрации — в этом порядке hybrid-failover пробует хранилища.
```

При включении Access, защищённого режима или управления тенантами используйте только фасад Hybrid. Для перехода на стабильные ключи нужна новая таблица. См. [миграцию](Partitions-ru.md).

## Оглавление

- [Подключение и выбор схемы](Registration-ru.md)
- [Чтение и запись потоков](Operations-ru.md)
- [Партиции и срок хранения](Partitions-ru.md)

## Лицензия

MIT
