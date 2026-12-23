# Configuration

[Русский](Readme-ru.md)

[← Sa.Outbox.PostgreSql](../Readme.md)

Start with the connection and one consumer group. Change a single group before changing defaults for every group.

## Cheat sheet: what to change where

| Task | Where |
|---|---|
| Connection, pool, `Search Path` | `WithDataSource(ds => ds.Options(...))` |
| Schema, table names, fill factors, migration, cleanup | `WithOutboxSettings(...)` (code) or `WithOutboxSettingsFromConfiguration("Sa:Outbox:Pg")` (appsettings) |
| One group's settings: batch, locks, attempts, intervals | section `Outbox:DeliveryGroups:{group}` or the `AddBatchConsumerSingleton` callback |
| Polling latency for every group | `WithPollingBudget(...)`, `WithPollingProfile(...)`, `WithPollingFromConfiguration(...)` |
| Tenants | `WithTenants(...)` in `AddSaOutbox` / `AddSaOutboxUsingPostgreSql(pg, outbox)` |
| Serializer | `WithMessageSerializer(...)` — in the core (shared) or in the PG provider |
| Permanent-failure handler | `WithPoisonHandler(...)` |
| Runtime: pause, live changes | `IOutboxConsumerManager` (`Pause` / `Resume` / `Apply`) |
| A custom schedule scope | one `scopeKey` in `AddSaOutboxUsingPostgreSql(scopeKey, pg, outbox)` |

## Guides

- [Connect the provider and bind options](Registration.md)
- [Rename tables and columns](Tables.md)
- [Create partitions and set retention](Maintenance.md)
- [Tune batches, locks and retries](Delivery.md)
- [Choose a polling profile](Polling.md)
- [Field defaults, serialization and examples](Examples.md)

## Registration flow (DI)

### Registration order

`AddSaOutboxUsingPostgreSql` collects settings and evaluates `Enabled` before registering services. A disabled provider registers nothing. Register each enabled key once and append settings with `ConfigureSaOutboxPostgreSql` before building the container.

Use `WithConnectionString` for a dedicated connection or `WithDataSource()` to borrow a registered data source. The schema starts with the connection's `Search Path`. Callbacks run in registration order. `WithSchema` sets the schema and `WithTablePrefix("events")` names the task table `events` and derives the other names from it.

Storage and polling settings are built and validated separately per key. See the [registration guide](../Setup/Readme.md) for examples.

### Where the values are actually consumed

| Settings | Consumer | Effect |
|---|---|---|
| `PgOutboxTableSettings` | `SqlOutboxBuilder` (all SQL templates) and `Partitional/Setup.cs` | Schema / table / column names are interpolated into every SQL statement; table creation uses `PartByList` (tenant + part / consumer group), `TimestampAs`, and `WithFillFactor` from these settings |
| `PgOutboxMigrationSettings` | `AddPartMigrationSchedule` → `Sa.Partitional.PostgreSql` migration job | The job `StartImmediate()` + `EveryTime(ExecutionInterval)`; each run ensures daily partitions exist for today .. today + `ForwardDays − 1`; `AsBackgroundJob = false` → job `Disable()` (still resolvable via `IPartitionMigrationService` for manual runs) |
| `PgOutboxCleanupSettings` | `AddPartCleanupSchedule` → `Sa.Partitional.PostgreSql` cleanup job | The job runs `EveryTime(ExecutionInterval)`; each run drops partitions older than `now − DropPartsAfterRetention` on every outbox table; `AsBackgroundJob = false` → job `Disable()` (still resolvable via `IPartitionCleanupService`) |
| `PgOutboxConsumeSettings` | `OutboxTaskLoader` | Floors the persisted offset per consumer group — see the `PgOutboxConsumeSettings` section |
