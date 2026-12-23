# Execute commands and read rows

[← Sa.Data.PostgreSql](Readme.md) · [Русский](Queries-ru.md)

## ExecuteNonQuery

Executes a SQL command that doesn't return data (INSERT / UPDATE / DELETE / DDL) and returns the number of affected rows.

```csharp
// Simple query
int affected = await dataSource.ExecuteNonQueryAsync("DELETE FROM sessions WHERE expired = true");

// With parameters
int affected = await dataSource.ExecuteNonQueryAsync("""
    INSERT INTO users (name, age) VALUES (@p0, @p1);
    """, [
        new NpgsqlParameter { ParameterName = "p0", Value = "Tom" },
        new NpgsqlParameter { ParameterName = "p1", Value = 18 }
    ]);
```

## ExecuteScalar / ExecuteScalarTyped

Returns the first value of the first row in the result. `ExecuteScalarTyped<T>` automatically casts the result, including support for `Guid`, `DateTime`, `DateTimeOffset`, and `DateOnly → DateTime`.

```csharp
// object? overload
object? count = await dataSource.ExecuteScalarAsync("SELECT COUNT(*) FROM users");

// Typed overload
int count = await dataSource.ExecuteScalarTypedAsync<int>("SELECT COUNT(*) FROM users");
long id = await dataSource.ExecuteScalarTypedAsync<long>("SELECT nextval('users_id_seq')");
Guid tenantId = await dataSource.ExecuteScalarTypedAsync<Guid>("SELECT tenant_uuid FROM tenants LIMIT 1");
```

## ExecuteReader

Streaming row reading with a callback — ideal for processing large results without loading into memory.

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

Reads all rows and collects them into `List<T>`.

```csharp
// Simple projection
var names = await dataSource.ExecuteReaderListAsync<string>(
    "SELECT name FROM users ORDER BY name",
    reader => reader.GetString(0));

// With parameters
var activeUsers = await dataSource.ExecuteReaderListAsync<(int Id, string Name)>(
    """SELECT id, name FROM users WHERE active = @active ORDER BY name""",
    reader => (reader.GetInt32(0), reader.GetString(1)),
    [new NpgsqlParameter { ParameterName = "active", Value = true }]);
```

## ExecuteReaderFirst

Returns the value of the first column of the **first** row. Only that row is fetched from the server — the rest of the result set is not read. Returns `default(T)` if the query returns no rows or the value is `NULL`.

Supported types: `int`, `long`, `short`, `byte`, `bool`, `double`, `float`, `decimal`, `char`, `string`, `DateTime`, `Guid`, `DateTimeOffset`, `TimeSpan`, `DateOnly`, `TimeOnly`, plus enums, any `Nullable<T>` of these and any other `IConvertible` type.

```csharp
// Returns 0 if the table is empty
int errorCount = await dataSource.ExecuteReaderFirstAsync<int>(
    "SELECT COUNT(*) FROM outbox_errors");

// Guid — automatic casting works (LIMIT is no longer required: only the first row is read)
Guid firstTenantId = await dataSource.ExecuteReaderFirstAsync<Guid>(
    "SELECT tenant_id FROM tenants ORDER BY created_at");

// Nullable and enums are supported too
int? maybeAge = await dataSource.ExecuteReaderFirstAsync<int?>(
    "SELECT age FROM users WHERE id = 42");
```

## DbCommandExtensions + INamePrefixProvider

Optimized API for adding parameterized commands with pre-cached parameter names (minimal allocations).

```csharp
// Declare a prefix provider
public class UserParams : INamePrefixProvider
{
    public static string[] GetPrefixes() => ["name", "age", "email"];
    public static int MaxIndex => 10;
}

// Use — names are generated as @name0, @name1, ..., @age0, ...
var cmd = new NpgsqlCommand("SELECT * FROM users WHERE name = @name0 AND age > @age0")
    .AddParam<UserParams>("name", "Tom", 0)
    .AddParam<UserParams>("age", 18, 0);
```
