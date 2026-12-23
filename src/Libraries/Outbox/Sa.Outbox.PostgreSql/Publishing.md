# Publish in a business transaction

[← Sa.Outbox.PostgreSql](Readme.md) · [Русский](Publishing-ru.md)

## Publishing inside a Caller Transaction

Normally every `PublishBatchAsync(...)` writes on its own connection and commits immediately (auto-commit). When the outbox write must commit **atomically** with your own database changes (the classic outbox transactionality), publish inside an `NpgsqlTransaction` you control:

```csharp
using Sa.Outbox.PostgreSql.Publication;   // PgOutboxPublisherExtensions
using Sa.Outbox.Publication;
using Sa.Data.PostgreSql;                 // IPgDataSource / PgTransaction

// Open the transaction through the base PostgreSQL data source:
IPgDataSource dataSource = services.GetRequiredService<IPgDataSource>();
await using PgTransaction sqlTx = await dataSource.BeginTransactionAsync(ct);

// Outbox rows go into the caller's transaction:
await publisher.PublishBatchAsync(events, tenantId: 1,
    options: PgOutboxPublishOptions.InTransaction(sqlTx.Transaction), cancellationToken: ct);

// ... your own inserts on sqlTx.Connection / sqlTx.Transaction ...

await sqlTx.CommitAsync(ct);     // outbox rows become visible atomically with your changes
// -- dispose without commit (or RollbackAsync) discards everything, outbox rows included
```

`PgOutboxPublishOptions.InTransaction(transaction, traceId)` creates options for both publication methods. Binary COPY uses the supplied transaction connection. The caller owns commit, rollback and disposal. Automatic retries are disabled inside external transactions.

Passing no context keeps the default auto-commit behavior. There is deliberately **no ambient/implicit scope** — the transaction is always an explicit argument.

Guards:

- The transaction must belong to the **same database** (host / port / database) as the outbox data source — a foreign transaction throws `InvalidOperationException` before anything is written.
- The connection must be open and the transaction must be its own active transaction; otherwise `InvalidOperationException`.

> **Partition bookkeeping** (`EnsureMsgParts`) always runs on the outbox's own connection, outside your transaction, so a rolled-back publish can leave an empty partition (or a type registry row) behind — harmless leftovers, cleaned up by the normal retention jobs.
>
> **Locking note:** while your transaction is open and has written to a partition, partition DDL from another publish on the same data source (e.g., a first message of a new tenant) can block until your transaction finishes. Commit (or roll back) before publishing more outside the transaction.

## Bulk publishing

Rules for high-volume publishing and what to measure in production — in a separate document:
[Bulk/Readme.md](Bulk/Readme.md).
