# Подключение и выбор схемы

[← Sa.HybridFileStorage.Postgres](Readme-ru.md) · [English](Registration.md)

Провайдер можно подключить через `IServiceCollection` или внутри `AddSaHybridFileStorage`. Выберите один вариант регистрации для каждого экземпляра.

```csharp
using Sa.HybridFileStorage;
using Sa.HybridFileStorage.Postgres;

services.AddSaHybridFileStorage(h => h
    .AddSaPostgreSqlFileStorage("files", b => b.FromConfiguration("Storage")));
```

## Как подключиться к существующему NpgsqlDataSource

Chained `AddDataSource(...)` необязателен. Если для хранилища не настроен собственный
источник, он резолвится в таком порядке:

1. keyed `IPgDataSource` под ключом модуля этой регистрации (chained `AddDataSource`);
2. дефолтный (безымянный) `IPgDataSource`, если вызван `AddSaPostgreSqlDataSource(...)`;
3. уже зарегистрированный в контейнере `NpgsqlDataSource` — например, через
   `Npgsql.DependencyInjection` (`AddNpgsqlDataSource(...)`) или
   `services.AddSingleton<NpgsqlDataSource>(...)` — обёрнутый так, что **переиспользуется
   общий пул подключений** и никогда не диспозится хранилищем.

```csharp
// Пул у приложения уже есть; хранилище едет на нём — строки подключения здесь вообще нет.
builder.Services.AddNpgsqlDataSource("Host=db.internal;Database=mydb;Username=u;Password=p");
builder.Services.AddSaPostgreSqlFileStorage("files", b => b
    .Options(ob => ob.Configure(o => o.TableName = "files")));
```

Если нет ни `IPgDataSource`, ни `NpgsqlDataSource`, разрешение хранилища падает с
`InvalidOperationException`, называющим обе отсутствующие регистрации.

## Как определяется схема

`SchemaName` необязателен. При значении `null` схема определяется один раз на старте:

1. явно заданный `SchemaName`, если он есть;
2. первый элемент `search_path` из connection string
   (`...;Search Path=storage,public` → `storage`);
3. `public`.

Отдельного метода `WithSearchPath` у билдера data source нет: `search_path` задаётся
только через строку подключения. `GetSearchPath()` её парсит, обращения к БД не происходит.

## Где проходит валидация

Проверки идут через стандартный options-пайплайн — на **первом чтении** опций (их
материализует хранилище, DDL или резолвер схемы), либо на старте хоста через
`ValidateOnStart()`:

| Проблема | Ошибка |
|----------|--------|
| `TableName`, `SchemaName` — не «голый» SQL-идентификатор (`[A-Za-z_][A-Za-z0-9_]*`, ≤ 63 символов) | `OptionsValidationException` с именем свойства |
| `TableName` пуст/не задан | `OptionsValidationException` |
| `StorageType` длиннее 10 символов или содержит `:`, `/`, `\` (становится схемой file ID) | `OptionsValidationException` |
| `Basket` вне 3–63 символов, не начинается с буквы/`_`, или содержит разделитель пути | `OptionsValidationException` |
| `ExpireDays < 0`, `CleanupBatchSize < 1` | `OptionsValidationException` |
| `MaxUploadSizeBytes` `< 0` | `OptionsValidationException` |
| `FileName` длиннее 512 символов или содержит NUL-байт | `ArgumentException` при загрузке |
| Две регистрации объявляют один и тот же `TableName` | `OptionsValidationException`, называющий оба ключа |
| Повторная регистрация с тем же **ключом** | `InvalidOperationException` на регистрации |
| `key` null/пуст/пробелы | `ArgumentException` на регистрации |

`TableName` используется и в DDL, и во всех запросах, поэтому некорректное значение
отвергается, а не переписывается молча: `"\"files\""` раньше тихо обрезалось до `files`.

## Справочник настроек

### PostgresFileStorageOptions

Опции плоские (без вложенных `PartOptions`/`CleanupOptions`/`StorageOptions`):

| Свойство | Описание | По умолчанию |
|----------|----------|-------------|
| `SchemaName` | Схема PostgreSQL (`null` = автоопределение из connection search_path, fallback `"public"`) | `null` |
| `TableName` | Имя таблицы для данных файлов — **обязательно**, уникально в рамках регистраций | — |
| `StorageType` | Префикс схемы в File ID | `"pg"` |
| `IsReadOnly` | Запрет операций записи/удаления | `false` |
| `Basket` | Имя контейнера | `"share"` |
| `PartitionByTenant` | Лист на клиента | true |
| `ExpireDays` | Срок в днях, 0 бессрочно | 0 |
| `CleanupInterval` | Интервал очистки | null |
| `CleanupBatchSize` | Лимит удаления за транзакцию | 1000 |
| `IndexFolders`, `IndexModifiedAt`, `IndexExtension` | Индексы каталога, времени изменения и расширения | true, true, false |
| `MaxUploadSizeBytes` | Максимальный размер загрузки в байтах; `0` — без лимита | `0` |

### Методы регистрации

| Метод | Описание |
|-------|----------|
| `AddSaPostgreSqlFileStorage(string key, Action<IPostgresFileStorageBuilder>?)` | Регистрация keyed-провайдера; возвращает `IServiceCollection` |
| `AddSaPostgreSqlFileStorage(string key, PostgresFileStorageOptions)` | То же из готового экземпляра (копируется, не удерживается) |
| `AddSaPostgreSqlFileStorage(string key, IOptions<PostgresFileStorageOptions>)` | То же из готового options-экземпляра |
| `AddSaPostgreSqlFileStorageChained(string key, Action<IPostgresFileStorageBuilder>?)` | То же, возвращает `IPartitionBuilder` для `.AddDataSource(...)` |

Ключи регистрации уникальны в рамках коллекции: повторный вызов с тем же ключом бросает
`InvalidOperationException` — он столкнулся бы на именованном options-экземпляре, на
keyed-модуле партиционирования и на keyed `IFileStorage`.

### DI-сервисы

| Сервис | Назначение |
|--------|------------|
| `IFileStorage` (keyed по ключу регистрации) | Сам провайдер (singleton на ключ) |
| `IFileStorage` (безымянный) | По одному alias на регистрацию — их hybrid-контейнер собирает в failover-цепочку |
| `PostgresFileStorageOptions` (именованы по ключу регистрации) | Живые опции хранилища; читаются через `IOptionsMonitor<...>.Get(key)` |
| `TimeProvider` | По умолчанию `TimeProvider.System`; свой экземпляр влияет на `UploadedAt` |

## Зависимости

| Пакет | Назначение |
|-------|-----------|
| `Sa.Data.PostgreSql` | Npgsql клиент (`IPgDataSource`) |
