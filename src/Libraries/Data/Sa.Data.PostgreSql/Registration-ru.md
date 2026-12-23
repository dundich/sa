# Подключение одной или нескольких БД

[← Sa.Data.PostgreSql](Readme-ru.md) · [English](Registration.md)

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
