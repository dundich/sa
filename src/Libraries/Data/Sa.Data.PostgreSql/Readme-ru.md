# Sa.Data.PostgreSql

**Русский** | [English](Readme.md)

Лёгкая обёртка над Npgsql для типичных операций с PostgreSQL — без ORM overhead, с поддержкой DI, AOT и минимальными аллокациями.

---

## Содержание

- [Быстрый старт](#быстрый-старт)
- [Регистрация (DI)](#регистрация-di)
  - [Через DI](#через-di)
  - [Из секции конфигурации](#из-секции-конфигурации)
  - [Переиспользование существующего NpgsqlDataSource](#переиспользование-существующего-npgsqldatasource)
  - [Несколько баз данных (keyed)](#несколько-баз-данных-keyed)
  - [Валидация](#валидация)
- [ExecuteNonQuery](#executenonquery)
- [ExecuteScalar / ExecuteScalarTyped](#executescalar--executescalartyped)
- [ExecuteReader](#executereader)
- [ExecuteReaderList](#executereaderlist)
- [ExecuteReaderFirst](#executereaderfirst)
- [BeginBinaryImport](#beginbinaryimport)
- [PgRetryStrategy](#pgretrystrategy)
- [DbCommandExtensions + INamePrefixProvider](#dbcommandextensions--inameprefixprovider)
- [Сравнение методов](#сравнение-методов)
- [Лицензия](#лицензия)

## Быстрый старт

```csharp
// Вариант 1: прямое создание
var dataSource = IPgDataSource.Create("Host=db;Database=mydb;Username=usr;Password=pwd");
// или из существующего NpgsqlDataSource — общий pool соединений
var dataSource = IPgDataSource.Create(new NpgsqlDataSource("Host=db;Database=mydb;Username=usr;Password=pwd"));

// Вариант 2: через DI — connection string идёт через стандартный конвейер options
services.AddSaPostgreSqlDataSource(b => b
    .Options(ob => ob.Configure(o => o.ConnectionString = "Host=db;Database=mydb;Username=usr;Password=pwd")));

// Вариант 3: из секции конфигурации
services.AddSaPostgreSqlDataSource(b => b.FromConfiguration("Postgres"));
```

---

## Регистрация (DI)

### Через DI

`AddSaPostgreSqlDataSource` принимает стандартный options-callback, поэтому настройка идёт через `Configure` / `PostConfigure` / `Validate`, как для любого другого типа опций, — а не через особый overload:

```csharp
services.AddSaPostgreSqlDataSource(b => b
    .Options(ob => ob.Configure(o => o.ConnectionString = "Host=db;Database=mydb;Username=usr;Password=pwd")));

// Использование:
var dataSource = serviceProvider.GetRequiredService<IPgDataSource>();
```

Основная опция — `ConnectionString`: пулинг, таймаут установки соединения и search path настраиваются внутри самой строки (например, `Host=…;Minimum Pool Size=5;Maximum Pool Size=100;Search Path=storage;Timeout=15`).

`ApplicationName` — отдельная опция, а не только ключ `Application Name` внутри строки: имя можно положить в конфигурацию рядом со строкой и перекрыть им значение из строки.

```csharp
services.AddSaPostgreSqlDataSource(b => b
    .Options(ob => ob.Configure(o =>
    {
        o.ConnectionString = "Host=db;Database=mydb;Username=usr;Password=pwd";
        o.ApplicationName = "orders-api";
    })));

// appsettings.json:
// { "Postgres": { "ConnectionString": "Host=…", "ApplicationName": "orders-api" } }
```

Значение попадает в `application_name` (`pg_stat_activity`, `current_setting('application_name')`). `null` или пробелы оставляют строку подключения нетронутой — действует ключ `Application Name` (или дефолт Npgsql); непустое значение перекрывает этот ключ, а остальные параметры — пулинг, таймаут установки соединения, `Search Path` — сохраняются. Когда `ConnectionString` пуст и data source заимствует `NpgsqlDataSource` из DI, опция не применяется: пул принадлежит его регистрации, поэтому имя задаётся там (`AddNpgsqlDataSource(cs, b => b.ConnectionStringBuilder.ApplicationName = "…")`).

`CommandTimeout` — таймаут выполнения одной команды в секундах, то есть ключ `Command Timeout` строки. `null` оставляет ключ (или дефолт Npgsql — 30 секунд) как есть, `0` — без ограничения:

```csharp
o.CommandTimeout = 180;             // код
// { "Postgres": { "CommandTimeout": 180 } }  — конфигурация
```

Таймаут действует на все команды этого источника; таймаут установки соединения и ожидания пула — по-прежнему ключ `Timeout` в строке (15 секунд по умолчанию). Отрицательное значение падает на валидации при первом resolve, а к заимствованному `NpgsqlDataSource` опция, как и `ApplicationName`, не применяется.

### Из секции конфигурации

```csharp
// appsettings.json:
// { "Postgres": { "ConnectionString": "Host=…;Database=…;Username=…;Password=…" } }
services.AddSaPostgreSqlDataSource(b => b.FromConfiguration("Postgres"));
```

Секция привязывается в фиксированном слоте **первой**, поэтому `Configure` из `Options(...)` имеет последнее слово. Действия `Options(...)` воспроизводятся после собственных `PostConfigure` и `Validate` регистрации, поэтому ваши проверки дополняют встроенные, а не заменяют их.

### Переиспользование существующего NpgsqlDataSource

Если `ConnectionString` пуст, data source строится из зарегистрированного в DI `NpgsqlDataSource` — с общим pool'ом соединений, а не со вторым. Обёртка никогда не dispose его; владельцем остаётся регистрация:

```csharp
services.AddSingleton(new NpgsqlDataSource("Host=db;Database=mydb;Username=usr;Password=pwd"));
services.AddSaPostgreSqlDataSource();
```

На keyed-инстансе пустая строка так же берёт `NpgsqlDataSource`, зарегистрированный с тем же ключом.

### Несколько баз данных (keyed)

Один контейнер может держать несколько независимых data source'ов — по одному на ключ. Каждый ключ получает свой именованный инстанс `PgDataSourceOptions` (свой connection string) и свою keyed-регистрацию `IPgDataSource`; разрешаются через `GetRequiredKeyedService<IPgDataSource>(key)`:

```csharp
services.AddSaPostgreSqlDataSource("orders", b => b
    .Options(ob => ob.Configure(o => o.ConnectionString = "Host=orders;Database=orders;Username=usr;Password=pwd")));
services.AddSaPostgreSqlDataSource("billing", b => b
    .Options(ob => ob.Configure(o => o.ConnectionString = "Host=billing;Database=billing;Username=usr;Password=pwd")));

// Использование:
var orders = serviceProvider.GetRequiredKeyedService<IPgDataSource>("orders");
var billing = serviceProvider.GetRequiredKeyedService<IPgDataSource>("billing");
```

Именованные опции читаются через `IOptionsMonitor<PgDataSourceOptions>.Get(key)`. Дефолтный data source (ключ `string.Empty`, он же результат вызова без ключа) дополнительно получает безымянный alias, поэтому `GetRequiredService<IPgDataSource>()` и `GetRequiredKeyedService<IPgDataSource>(string.Empty)` возвращают один и тот же инстанс.

В 0.22 `PgDataSourceResolver` сначала ищет `IPgDataSource` и `NpgsqlDataSource` с указанным ключом, затем общие источники в том же порядке. `TryResolve` возвращает `false` при отсутствии источника. Исключения зарегистрированной фабрики передаются вызывающему коду.

Ключ `string.Empty` — это исходный безымянный data source: одноаргументная форма `AddSaPostgreSqlDataSource(configure)` делегирует в `AddSaPostgreSqlDataSource(string.Empty, configure)`, поэтому существующий код не меняется.

### Валидация

Строка подключения нормализуется (trim) в `PostConfigure` и затем валидируется при выходе: непустое значение должно разбираться как connection string PostgreSQL (проверка тем же `NpgsqlConnectionStringBuilder`, что использует Npgsql, — поэтому опечатка в `Host=` всплывает ранним `OptionsValidationException`, а не голым `FormatException` посреди первого запроса); пустое значение валидно только при зарегистрированном в коллекции `NpgsqlDataSource`.

`ValidateOnStart()` превращает некорректную конфигурацию в `OptionsValidationException` на старте хоста; та же проверка срабатывает и при первом чтении `IOptions<PgDataSourceOptions>.Value` — то есть при первом resolve data source, — так что даже «голый» `ServiceCollection` падает быстро, а не посреди запроса.

Валидатор — явный `IValidateOptions<PgDataSourceOptions>`, а не `ValidateDataAnnotations()`: последний помечен `RequiresUnreferencedCode` (IL2026) и ломает Native AOT, ради которого эта сборка и существует.

Data source настраивается один раз **на ключ** — второй *настраивающий* вызов (с callback'ом `configure` — секция через `FromConfiguration`, настройки через `Options(...)`) для того же ключа бросает `InvalidOperationException`, иначе оба `Configure`-callback'а применились бы к одному инстансу опций и настройки тихо слитались бы. Вызов для другого ключа всегда разрешён — это и есть смысл keyed-регистрации. Повторные «голые» вызовы (без callback'а) разрешены по дизайну: `AddSaPartitional` и `AddSaOutboxUsingPostgreSql` каждый регистрируют «голый» data source, а единственный настраивающий вызов — где бы он ни стоял, — и есть тот, что действует.

---

## ExecuteNonQuery

Выполняет SQL-команду, которая не возвращает данные (INSERT / UPDATE / DELETE / DDL), и возвращает число затронутых строк.

```csharp
// Простой запрос
int affected = await dataSource.ExecuteNonQuery("DELETE FROM sessions WHERE expired = true");

// С параметрами
int affected = await dataSource.ExecuteNonQuery("""
    INSERT INTO users (name, age) VALUES (@p0, @p1);
    """, [
        new NpgsqlParameter { ParameterName = "p0", Value = "Tom" },
        new NpgsqlParameter { ParameterName = "p1", Value = 18 }
    ]);
```

---

## ExecuteScalar / ExecuteScalarTyped

Возвращает первое значение первой строки результата. `ExecuteScalarTyped<T>` автоматически кастует результат, включая поддержку `Guid`, `DateTime`, `DateTimeOffset` и `DateOnly → DateTime`.

```csharp
// object? перегрузка
object? count = await dataSource.ExecuteScalar("SELECT COUNT(*) FROM users");

// Типизированная перегрузка
int count = await dataSource.ExecuteScalarTyped<int>("SELECT COUNT(*) FROM users");
long id = await dataSource.ExecuteScalarTyped<long>("SELECT nextval('users_id_seq')");
Guid tenantId = await dataSource.ExecuteScalarTyped<Guid>("SELECT tenant_uuid FROM tenants LIMIT 1");
```

---

## ExecuteReader

Потоковое чтение строк с callback'ом — идеально для обработки больших результатов без загрузки в память.

```csharp
int processed = 0;
await dataSource.ExecuteReader("SELECT id, name FROM users", (reader, rowIndex) =>
{
    int id = reader.GetInt32(0);
    string name = reader.GetString(1);
    Console.WriteLine($"{rowIndex}: {id} → {name}");
    processed++;
});
Console.WriteLine($"Processed {processed} rows");
```

---

## ExecuteReaderList

Читает все строки и собирает их в `List<T>`.

```csharp
// Простая проекция
var names = await dataSource.ExecuteReaderList<string>(
    "SELECT name FROM users ORDER BY name",
    reader => reader.GetString(0));

// С параметрами
var activeUsers = await dataSource.ExecuteReaderList<(int Id, string Name)>(
    """SELECT id, name FROM users WHERE active = @active ORDER BY name""",
    reader => (reader.GetInt32(0), reader.GetString(1)),
    [new NpgsqlParameter { ParameterName = "active", Value = true }]);
```

---

## ExecuteReaderFirst

Возвращает значение первого столбца **первой** строки. С сервера вычитывается только эта строка — остальной результат не читается. Возвращает `default(T)`, если строк нет или значение `NULL`.

Поддерживаемые типы: `int`, `long`, `short`, `byte`, `bool`, `double`, `float`, `decimal`, `char`, `string`, `DateTime`, `Guid`, `DateTimeOffset`, `TimeSpan`, `DateOnly`, `TimeOnly`, а также enum, любой `Nullable<T>` из перечисленных и любой другой `IConvertible`-тип.

```csharp
string name = await dataSource.ExecuteReaderFirst<string>("SELECT name FROM users WHERE id = 42");
// → "Tom" или default(string) если не найдено

int? age = await dataSource.ExecuteReaderFirst<int?>("SELECT age FROM users WHERE id = 42");
```

---

## BeginBinaryImport

Быстрый бинарный импорт через COPY BINARY.

```csharp
ulong imported = await dataSource.BeginBinaryImport(
    "COPY users (name, email) FROM stdin BINARY",
    async (writer, ct) =>
    {
        foreach (var user in users)
        {
            await writer.StartRowAsync(ct);
            await writer.WriteAsync(user.Name, ct);
            await writer.WriteAsync(user.Email, ct);
        }
        return await writer.CompleteAsync(ct);
    },
    cancellationToken);

Console.WriteLine($"Imported {imported} rows");
```

---

## PgRetryStrategy

Повторы с jitter для транзитных ошибок Npgsql.

```csharp
using Sa.Data.PostgreSql;

// Автоматически повторяет при транзитных ошибках (сброс соединения, таймаут и т.д.)
var result = await PgRetryStrategy.ExecuteWithRetry(
    async ct =>
    {
        using var conn = await dataSource.OpenDbConnection(ct);
        return await conn.OpenAsync(ct);
    },
    retryCount: 5,
    initialDelay: 530);
```

---

## DbCommandExtensions + INamePrefixProvider

Оптимизированный API для добавления параметризированных команд с предварительно закэшированными именами параметров (минимальные аллокации).

```csharp
// Объявите провайдер префиксов
public class UserParams : INamePrefixProvider
{
    public static string[] GetPrefixes() => ["name", "age", "email"];
    public static int MaxIndex => 10;
}

// Используйте — имена генерируются как @name0, @name1, ..., @age0, ...
var cmd = new NpgsqlCommand("SELECT * FROM users WHERE name = @name0 AND age > @age0")
    .AddParam<UserParams>("name", "Tom", 0)
    .AddParam<UserParams>("age", 18, 0);
```

---

## Сравнение методов

| Метод | Возврат | Когда использовать |
|-------|---------|-------------------|
| `ExecuteNonQuery` | `int` (строки) | INSERT / UPDATE / DELETE / DDL |
| `ExecuteScalar` | `object?` | Одиночное значение, нужна ручная casts |
| `ExecuteScalarTyped<T>` | `T` | Одиночное значение с авто-кастомом (Guid, DateTime, DateTimeOffset, DateOnly) |
| `ExecuteReader` | `int` (строки) | Потоковая обработка, много строк |
| `ExecuteReaderList<T>` | `List<T>` | Маленький результат, собрать всё |
| `ExecuteReaderFirst<T>` | `T` | Первая строка, первый столбец |
| `BeginBinaryImport` | `ulong` (строки) | Массовый импорт через COPY BINARY |

---

## Лицензия

MIT
