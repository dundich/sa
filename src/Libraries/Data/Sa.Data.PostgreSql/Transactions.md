# Binary import, retries and transactions

[← Sa.Data.PostgreSql](Readme.md) · [Русский](Transactions-ru.md)

## BeginBinaryImport

Fast binary data import via COPY — orders of magnitude faster than individual INSERTs.

```csharp
ulong imported = await dataSource.BeginBinaryImportAsync(
    "COPY bulk_data (id, payload, created_at) FROM STDIN BINARY",
    async (writer, ct) =>
    {
        foreach (var item in items)
        {
            writer.StartRow();
            writer.Write(item.Id, NpgsqlDbType.Integer);
            writer.Write(item.Payload, NpgsqlDbType.Bytea);
            writer.Write(item.CreatedAt.ToUnixTimeMilliseconds(), NpgsqlDbType.Timestamp);
        }
        return await writer.CompleteAsync(ct);
    },
    cancellationToken);

Console.WriteLine($"Imported {imported} rows");
```

## PgRetryStrategy

Retry with jitter for transient Npgsql errors.

```csharp
using Sa.Data.PostgreSql;

// Automatically retries on transient errors (connection reset, timeout, etc.)
var result = await PgRetryStrategy.ExecuteWithRetry(
    async ct =>
    {
        using var conn = await dataSource.OpenDbConnection(ct);
        return await conn.OpenAsync(ct);
    },
    retryCount: 5,
    initialDelay: 530);
```

## PgTransaction (IPgDataSource.BeginTransaction)

`IPgDataSource.BeginTransaction(...)` opens a PostgreSQL transaction on the data source without juggling connection lifetime — the returned `PgTransaction` owns the connection and the transaction, and returns the connection to the pool on dispose.

```csharp
using Sa.Data.PostgreSql;

IPgDataSource dataSource = services.GetRequiredService<IPgDataSource>();

await using PgTransaction sqlTx = await dataSource.BeginTransaction(ct);

// Reuse the same connection + transaction for several components of one unit of work,
// e.g. an outbox write that must commit atomically with your own inserts:
await somethingWritingInTheTransaction(sqlTx.Transaction, ct);

await sqlTx.CommitAsync(ct);        // commit → all writes visible together
// dispose without commit → rollback, connection returned to the pool
```

- `BeginTransaction` is a regular member of the `IPgDataSource` contract; `PgDataSource` implements it on top of `OpenDbConnection`.
- The transaction targets whichever data source the `IPgDataSource` instance represents — for the default (unnamed) data source that is the shared/default one.
- `PgTransaction.Connection` — the open connection, `PgTransaction.Transaction` — its active transaction.
- Dispose rolls back an uncommitted transaction (best effort) and returns the connection to the pool; `CommitAsync` / `RollbackAsync` mark it completed so dispose is then a no-op for the transaction itself.
- `IPgDataSource.GetConnectionString()` returns the underlying connection string of the data source (Npgsql omits the password unless `Persist Security Info` is set) — used, for example, to verify that a caller-supplied transaction targets the same database.
