# Бинарный импорт, повторы и транзакции

[← Sa.Data.PostgreSql](Readme-ru.md) · [English](Transactions.md)

## BeginBinaryImport

Быстрый бинарный импорт через COPY BINARY.

```csharp
ulong imported = await dataSource.BeginBinaryImportAsync(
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

## Транзакции

[Пример с PgTransaction](Transactions.md)
