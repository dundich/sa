# Публикация в транзакции приложения

[← Sa.Outbox.PostgreSql](Readme-ru.md) · [English](Publishing.md)

## Публикация внутри транзакции вызывающего кода

Обычно каждый `PublishBatchAsync(...)` пишет на собственном подключении и сразу коммитится (auto-commit).
Когда запись в outbox должна закоммититься **атомарно** с вашими собственными изменениями в БД
(классическая транзакционность outbox), публикуйте внутри `NpgsqlTransaction`, которым управляете вы:

```csharp
using Sa.Outbox.PostgreSql.Publication;   // PgOutboxPublisherExtensions
using Sa.Outbox.Publication;
using Sa.Data.PostgreSql;                 // IPgDataSource / PgTransaction

// Транзакцию открывает базовый data source PostgreSQL:
IPgDataSource dataSource = services.GetRequiredService<IPgDataSource>();
await using PgTransaction sqlTx = await dataSource.BeginTransactionAsync(ct);

// Строки outbox уходят в транзакцию вызывающего кода:
await publisher.PublishBatchAsync(events, tenantId: 1,
    options: PgOutboxPublishOptions.InTransaction(sqlTx.Transaction), cancellationToken: ct);

// ... ваши собственные INSERT на sqlTx.Connection / sqlTx.Transaction ...

await sqlTx.CommitAsync(ct);     // строки outbox становятся видимыми атомарно с вашими изменениями
// -- dispose без commit (или RollbackAsync) откатывает всё, включая строки outbox
```

`PgOutboxPublishOptions.InTransaction(transaction, traceId)` создаёт параметры для обоих методов публикации. Binary COPY использует подключение переданной транзакции. Commit, rollback и dispose выполняет вызывающий код. Автоматический retry внутри внешней транзакции отключён.

Если контекст не передан — работает обычный auto-commit. Специально **нет никакого ambient/implicit
scope** — транзакция всегда передаётся явным аргументом.

Проверки:

- Транзакция обязана принадлежать **той же базе данных** (host / port / database), что и data source
  outbox — чужая транзакция выбрасывает `InvalidOperationException` до записи чего-либо.
- Подключение должно быть открытым, а транзакция — его собственной активной транзакцией; иначе
  `InvalidOperationException`.

> **Служебные записи** (`EnsureMsgParts`) всегда выполняются на собственном подключении outbox,
> вне вашей транзакции, поэтому после отката публикации могут остаться пустая партиция (или строка
> в реестре типов) — безвредный мусор, который убирают штатные задачи очистки.
>
> **Про блокировки:** пока ваша транзакция открыта и уже писала в партицию, DDL-партиционирование из
> другой публикации на том же data source (например, первое сообщение нового тенанта) может ждать
> завершения вашей транзакции. Коммитьте (или откатывайте) до того, как продолжите публиковать вне
> транзакции.

## Массовая вставка

Правила публикации на больших объёмах и что мерить в проде — в отдельном документе:
[Bulk/Readme-ru.md](Bulk/Readme-ru.md).
