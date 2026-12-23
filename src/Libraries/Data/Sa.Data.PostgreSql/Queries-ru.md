# Команды и чтение строк

[← Sa.Data.PostgreSql](Readme-ru.md) · [English](Queries.md)

## ExecuteNonQuery

Выполняет SQL-команду, которая не возвращает данные (INSERT / UPDATE / DELETE / DDL), и возвращает число затронутых строк.

```csharp
// Простой запрос
int affected = await dataSource.ExecuteNonQueryAsync("DELETE FROM sessions WHERE expired = true");

// С параметрами
int affected = await dataSource.ExecuteNonQueryAsync("""
    INSERT INTO users (name, age) VALUES (@p0, @p1);
    """, [
        new NpgsqlParameter { ParameterName = "p0", Value = "Tom" },
        new NpgsqlParameter { ParameterName = "p1", Value = 18 }
    ]);
```

## ExecuteScalar / ExecuteScalarTyped

Возвращает первое значение первой строки результата. `ExecuteScalarTyped<T>` автоматически кастует результат, включая поддержку `Guid`, `DateTime`, `DateTimeOffset` и `DateOnly → DateTime`.

```csharp
// object? перегрузка
object? count = await dataSource.ExecuteScalarAsync("SELECT COUNT(*) FROM users");

// Типизированная перегрузка
int count = await dataSource.ExecuteScalarTypedAsync<int>("SELECT COUNT(*) FROM users");
long id = await dataSource.ExecuteScalarTypedAsync<long>("SELECT nextval('users_id_seq')");
Guid tenantId = await dataSource.ExecuteScalarTypedAsync<Guid>("SELECT tenant_uuid FROM tenants LIMIT 1");
```

## ExecuteReader

Потоковое чтение строк с callback'ом — идеально для обработки больших результатов без загрузки в память.

```csharp
int processed = 0;
await dataSource.ExecuteReaderAsync("SELECT id, name FROM users", (reader, rowIndex) =>
{
    int id = reader.GetInt32(0);
    string name = reader.GetString(1);
    Console.WriteLine($"{rowIndex}: {id} → {name}");
    processed++;
});
Console.WriteLine($"Processed {processed} rows");
```

## ExecuteReaderList

Читает все строки и собирает их в `List<T>`.

```csharp
// Простая проекция
var names = await dataSource.ExecuteReaderListAsync<string>(
    "SELECT name FROM users ORDER BY name",
    reader => reader.GetString(0));

// С параметрами
var activeUsers = await dataSource.ExecuteReaderListAsync<(int Id, string Name)>(
    """SELECT id, name FROM users WHERE active = @active ORDER BY name""",
    reader => (reader.GetInt32(0), reader.GetString(1)),
    [new NpgsqlParameter { ParameterName = "active", Value = true }]);
```

## ExecuteReaderFirst

Возвращает значение первого столбца **первой** строки. С сервера вычитывается только эта строка — остальной результат не читается. Возвращает `default(T)`, если строк нет или значение `NULL`.

Поддерживаемые типы: `int`, `long`, `short`, `byte`, `bool`, `double`, `float`, `decimal`, `char`, `string`, `DateTime`, `Guid`, `DateTimeOffset`, `TimeSpan`, `DateOnly`, `TimeOnly`, а также enum, любой `Nullable<T>` из перечисленных и любой другой `IConvertible`-тип.

```csharp
string name = await dataSource.ExecuteReaderFirstAsync<string>("SELECT name FROM users WHERE id = 42");
// → "Tom" или default(string) если не найдено

int? age = await dataSource.ExecuteReaderFirstAsync<int?>("SELECT age FROM users WHERE id = 42");
```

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
