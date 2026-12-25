# Upgrade the API and database

[← Sa.Outbox.PostgreSql](Readme.md) · [Русский](Upgrading-ru.md)

## Migrating to 0.23

Upgrades to 0.23 require a database originally created with 0.22. The migration assumes that TaskQueue already contains the original message sequences and leaves existing task rows unchanged.

**No manual SQL is needed by default.** With `MigrationSettings.AsBackgroundJob = true`,
publishing and delivery wait for the first successful migration of their provider. The first
operation can run the migration before the scheduler starts. This requires DDL permissions.
If migration fails, the operation fails before writing or renting messages. The next attempt
can retry. Subsequent partition migrations run on schedule.

With `AsBackgroundJob = false`, the application must prepare the schema before use.
For a manual upgrade from 0.22, substitute the partitioned message table and configured column
names below. Existing rows default to zero and retain trace-level correlation.

```sql
ALTER TABLE <message_table>
  ADD COLUMN IF NOT EXISTS msg_span_id BIGINT NOT NULL DEFAULT 0,
  ADD COLUMN IF NOT EXISTS msg_trace_flags SMALLINT NOT NULL DEFAULT 0;
```

Use `IOutboxMessagePublisher.PublishAsync` for one message and `PublishBatchAsync` for a collection.
Both accept `OutboxPublishOptions` and return `ValueTask<ulong>` with the accepted count.
Acceptance inside a caller-owned transaction still requires commit. Tenant grouping is available
through extension methods.

```csharp
await publisher.PublishAsync(message, tenantId: 1, cancellationToken: ct);
await publisher.PublishBatchAsync(messages, tenantId: 1,
    options: new(TraceId: traceId), cancellationToken: ct);
```

`PublishSingle`, `Publish`, `PublishSingleWithTrace` and `IOutboxMessagePublisherWithTrace`
have been removed. Replace `AddMetadataWithTraceId` with `AddMetadata` and its optional `getTraceId`.
PostgreSQL transactions use `PgOutboxPublishOptions.InTransaction(tx, traceId)`.
Redis rejects a non-null `Context` before writing.

Trace resolution follows call options, metadata, the active W3C Activity, then a generated UUID v7.
`Guid.Empty` means no override. ASP.NET Core activities flow automatically, including when Outbox
telemetry is disabled. A trace id can correlate multiple messages. An explicit message trace id
does not change the HTTP request Activity.

## Migrating to 0.22

### Schema addition: `msg_trace_id`

0.22 adds the `msg_trace_id` column to the message table. An existing database receives it from the
Partitional post-hook (`SqlAddTraceIdColumnToMsgTable`), which runs on a migration pass. The column
deliberately gets no index — the trace lookup is bounded by tenant + day window and scans the
pruned leaves like the unindexed payload-id lookups (see the `__msg$` index rule in
[Bulk/Readme.md](Bulk/Readme.md)).

Since 0.23, publishing and delivery wait for the schema upgrade in automatic mode.
For trace lookups before the first operation, wait for the migration with
`IPartitionMigrationService.WaitMigrationAsync` and check its result. When automatic
migration is disabled, run `MigrateAsync` before serving traffic.

Old (0.21) binaries against the upgraded schema are safe: the `COPY` column list does not name the
new column and rows they write keep the `'{Guid.Empty}'` default — which is why `GetByTraceIdAsync`
rejects an empty `Guid`.

### Automatic cursor translation (pre-`msg_seq` deployments)

A database created before the `msg_seq` cursor has `__offset$.group_offset_seq = 0` for every group
while the legacy UUID `group_offset` still holds the real position. The migration post-hook
(`SqlTranslateLegacyCursors`) translates it in the same pass that adds the column: the live cursor
becomes `min(msg_seq among the messages above the legacy id) - 1`; when nothing sorts above the
legacy id (the group was at the head) it becomes the tenant's `max(msg_seq)`. Nothing has to be run
by hand.

The data step is guarded by `group_offset_seq = 0 AND group_offset <> empty`, so a schema-only pass
on a fresh or already-upgraded database matches no rows. A group whose translation is legitimately
`0` — its legacy cursor sorts below the first message ever inserted, which an unstarted group
initialized with a floor has — keeps matching, so the statement runs again on each migration pass
until that group advances its cursor. That re-run scans the tenant's message partitions: bounded by
retention, but not free.

The translation is conservative — a message with a higher `msg_id` but a lower `msg_seq` stays above
the boundary and is delivered, so the price is possible duplicates, never a skip (at-least-once). If
exact historical ordering matters, renumber `msg_seq` by `msg_id` as a separate one-off operation;
the cursor translation does not require it.

Two operational notes:

- `group_offset` is only read by this version. Setting `group_offset_seq = 0` by hand to replay a
  group is therefore undone by the next migration pass while the legacy column still holds the old
  position.
- On a large legacy tenant the step is one scan of that tenant's message partitions per
  `(group, tenant)` row, inside the migration run's deadline (`RunTimeout`, 10 s for the whole run
  by default). If it does not fit, the run is cancelled and retried; until it completes, a group
  that starts consuming begins at `0` and replays its history — the pre-0.22 behaviour this step
  exists to avoid. For such a database, run the migration pass with delivery disabled
  (`MigrationSettings.AsBackgroundJob = false`) before the new binaries serve traffic.

### Code changes

| Before | After |
|---|---|
| Named provider with a trailing key | Move the key first in `AddSaOutboxUsingPostgreSql("orders", pg, outbox)`. Omit it for the default provider. Recompile the application. |
| Registering one key twice | A second enabled registration throws `InvalidOperationException`. Append settings with `ConfigureSaOutboxPostgreSql`. |
| `Sa.Outbox.PostgreSql.Serialization.IOutboxMessageSerializer` | Implement `Sa.Outbox.Serialization.IOutboxMessageSerializer`. For a shared serializer use `AddSaOutbox(b => b.WithMessageSerializer<MySerializer>())`. |
| Resolving a PostgreSQL serializer without a key | Use `sp.GetRequiredKeyedService<IOutboxMessageSerializer>(OutboxScope.DefaultKey)` or the named provider key. Check how other providers read existing payloads if they inherited the default provider's codec. |
| Previous transaction extensions | Pass `PgOutboxPublishOptions.InTransaction(tx, traceId)` as `options` to `PublishAsync` or `PublishBatchAsync`. |
| `Commands.ErrorInfo`, `Services.LoadGroupResult`, `SqlBuilder.Setup` | These types are internal. Use `IPgOutboxMessageTracker` to read statuses. |
| `Sa.Outbox.PostgreSql.IdGen.IOutboxIdGenerator` | moved to `Sa.Outbox.IdGen.IOutboxIdGenerator`; update the `using` and the DI registration (the interface signature is unchanged) |
| a provider failure from `PublishBatchAsync` surfaced as its own exception (`PostgresException`, the database guard's `InvalidOperationException`) | wrapped in `Sa.Outbox.Exceptions.OutboxPublishException`; the original is `InnerException`, and `Sent`/`Items` describe the failing chunk |

- **A custom id generator**: implement `Sa.Outbox.IdGen.IOutboxIdGenerator` and register it anywhere
  in the container. The core adds the default only when no registration exists; a registration made
  after `AddSaOutbox` still wins.
- **Publishing error handling**: unwrap `InnerException` where a provider-specific type used to be
  caught. On the transaction path `Sent` counts accepted messages, not committed ones — the whole
  transaction rolls back.

## Migrating 0.17 → 0.18 (existing deployments)

**The database schema does not change.** The tables, columns, partitions, `__offset$` and the
`msg_seq` cursor are the same; `OutboxRentToken` lives in memory only. No data migration is needed.

### Code changes

| Before | After |
|---|---|
| `IOutboxBulkWriter`: 4 overloads, the legacy one abstract | one abstract `InsertBulk(batch, context, ct)`; the legacy overloads and `OutboxMessage<T>` are removed |
| `OutboxDeliveryMessage<T>(OutboxId, OutboxMessage<T>, DeliveryInfo)` | a flat record `(OutboxId, PayloadId, Payload, PartInfo, DeliveryInfo, RentToken)` |
| `IOutboxPlugin` (commented out) | `AddOutboxProvider(descriptor, builder)` |
| — | `IOutboxProviderRegistry`, `IOutboxPublisherResolver`, `IOutboxHealth` |

- **A custom writer** (if any): implement `InsertBulk(batch, context, ct)` and register it with
  `AddOutboxProvider(...).WithBulkWriter(sp => new MyWriter(...))`.
- **A custom consumer** keeps working: string keys and the string overloads of
  `IOutboxConsumerManager` are preserved.
- The PG/Redis packages are already on the new contracts — an application that only uses
  `AddSaOutbox`/`AddSaOutboxUsingPostgreSql` and `IOutboxMessagePublisher` needs no changes.

### Registration

- The default provider key stays `"outbox"`; its unkeyed aliases are kept:
  `IOutboxMessagePublisher`, `IOutboxProviderRegistry`, `PgOutboxSettings` (+ components),
  `PgPollingSettings`, `IDatabase` (Redis), and the three storage contracts. Existing code that
  resolves them without a key keeps working.
- New one-call overload: `AddSaOutboxUsingPostgreSql(cfg, outbox)`, with `scopeKey` written once.
- `WithOutboxSettings`/`WithPolling` actions are now per provider; one registration no longer affects
  a second provider.

### Adding a second PG provider

1. Give it **its own schema** (or its own table names):
   `WithOutboxSettings((_, s) => s.TableSettings.WithSchema("billing"))`.
2. The startup `PgMultiProviderGuard` fails when two providers point at the same tables (every
   message would be delivered twice), i.e. the same `(host, port, database)` with the same
   schema/table names.
3. The second provider's partitions are created by its own migration job (in its own schema).
4. Consumer groups may now share an id across providers: the manager and consumers are addressed by
   `(providerKey, groupId)`; the string overloads throw an ambiguity error.

### Moving an existing outbox to a non-default key

- The PG storage does not change: same schema/tables/cursors, so stored messages and offsets are read
  as before.
- The data source becomes keyed (`AddSaPostgreSqlDataSource(key, ...)`); a borrowed unkeyed
  `NpgsqlDataSource` is still found through `PgDataSourceResolver`.
- The schedule and the partitional module move to the new scope key.

### Rollback

0.18 writes no new schema, so rolling back to 0.17 is safe. The only trace is the second provider's
tables if it already created partitions; they simply stay unused.

> Redis: moving an existing provider to a non-default key changes the stream prefix
> (`sa:outbox` → `sa:outbox:{key}`). Set the prefix explicitly via `WithOutboxSettings` to keep the old
> keys.
