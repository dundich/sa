# Sa.Data.PostgreSql

[Русский](Readme-ru.md)

Lightweight Npgsql wrapper for common PostgreSQL operations — no ORM overhead, with DI, Native AOT support, and minimal allocations.

Use one data source per database and reuse its connection pool. A successful `SELECT 1` confirms connectivity before you add a real query.

## Installation

```bash
dotnet add package Sa.Data.PostgreSql
```

## Method Comparison

| Method | Return | When to use |
|--------|--------|-------------|
| `ExecuteNonQuery` | `int` (rows) | INSERT / UPDATE / DELETE / DDL |
| `ExecuteScalar` | `object?` | Single value, manual cast needed |
| `ExecuteScalarTyped<T>` | `T` | Single value with auto-cast (Guid, DateTime, DateTimeOffset, DateOnly) |
| `ExecuteReader` | `int` (rows) | Streaming processing, many rows |
| `ExecuteReaderList<T>` | `List<T>` | Small result, collect everything |
| `ExecuteReaderFirst<T>` | `T` | First row, first column |
| `BeginBinaryImport` | `ulong` (rows) | Mass import via COPY BINARY |

## Check the connection

Set `PG_CONNECTION` to the connection string of a test database.

```csharp
using Sa.Data.PostgreSql;

await using var db = IPgDataSource.Create(Environment.GetEnvironmentVariable("PG_CONNECTION")!);
Console.WriteLine(await db.ExecuteScalarTypedAsync<int>("SELECT 1"));
```

## Guides

[Browse the guides on GitHub](https://github.com/dundich/Sa/tree/main/src/Libraries/Data/Sa.Data.PostgreSql)

- [Register one or more databases](Registration.md)
- [Execute commands and read rows](Queries.md)
- [Binary import, retries and transactions](Transactions.md)

## Pool identity

`PgDataSourceResolver.SharesPool(first, second)` recognizes the same source and wrappers created
by `IPgDataSource.Create(pool)` over one Npgsql pool. Equal connection strings alone do not establish
pool identity. The check opens no connections and transfers no ownership.

## License

MIT
