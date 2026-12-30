# Rename tables and columns

[← Configuration](Readme.md) · [Русский](Tables-ru.md)

## PgOutboxTableSettings

### Top-level properties

| Property | Type | Default | Description |
|---|---|---|---|
| `DatabaseSchemaName` | `string` | `"public"` | Schema that owns all six outbox tables. Auto-inherited from the connection's `Search Path` before user configuration; set it explicitly to override |
| `TaskQueue` | `TaskQueueTable` | `new()` | The active task queue (read-write, `SKIP LOCKED`) — table name = base name |
| `Message` | `MessageTable` | `new()` | Source messages (read-only, bulk BINARY COPY target) |
| `Delivery` | `DeliveryTable` | `new()` | Delivery history (read-only) |
| `Error` | `ErrorTable` | `new()` | Permanent delivery errors |
| `Type` | `TypeTable` | `new()` | Message-type registry (type id ↔ name); **no `FillFactor` property** |
| `Offset` | `OffsetTable` | `new()` | Consumer-group offsets (advisory-locked); **no `FillFactor` property** |

A public static nested class `Defaults` holds the two name constants: `DatabaseSchemaName = "public"` and `DatabaseTableName = "outbox"` (the default base table name from which all six names derive).

### Tables

| Settings property | Class | Default table name | Suffix | `FillFactor` default | Role |
|---|---|---|---|---|---|
| `TaskQueue` | `TaskQueueTable` | `outbox` | — | `40` | Active task queue (`SKIP LOCKED`) |
| `Message` | `MessageTable` | `outbox__msg$` | `__msg$` | `100` | Source messages, append-only (BINARY COPY), never updated |
| `Delivery` | `DeliveryTable` | `outbox__log$` | `__log$` | `100` | Delivery history, read-only |
| `Error` | `ErrorTable` | `outbox__error$` | `__error$` | `100` | Permanent errors, read-only |
| `Type` | `TypeTable` | `outbox__type$` | `__type$` | — (no property) | Type registry; created by the auxiliary `SqlCreateTypeTable` statement (plain `CREATE TABLE IF NOT EXISTS`, PostgreSQL default fill factor) |
| `Offset` | `OffsetTable` | `outbox__offset$` | `__offset$` | — (no property) | Offsets per consumer group + tenant; created by the auxiliary `SqlCreateOffsetTable` statement |

New `TaskQueue` partitions use a fill factor of `40` by default, leaving about 60% of each page for new row versions. This makes HOT updates more likely during lease acquisition and ACK. Pending tasks can take up more space. An explicit `WithPartitions(p => p.TaskQueue.WithFillFactor(50))` overrides `TableSettings.TaskQueue.FillFactor`. Changing the setting leaves existing partitions unchanged.

All `FillFactor` setters accept values from 10 through 100 and throw `ArgumentOutOfRangeException` outside that range.

### Columns

Each table exposes a get-only `Fields` object holding one string property per column; every property defaults to the matching `OutboxFieldDefaults` constant. The `Fields.All()` method returns the exact PostgreSQL column definitions used at table creation.

#### Message table (`__msg$`)

| Property | Default name | Column definition | Description |
|---|---|---|---|
| `MsgSeq` | `msg_seq` | `BIGSERIAL NOT NULL` | Message identity and cursor order |
| `TenantId` | `tenant_id` | `INT NOT NULL DEFAULT 0` | Tenant id; first partitioning key |
| `MsgPart` | `msg_part` | `TEXT NOT NULL` | Message part; second partitioning key |
| `MsgPayloadId` | `msg_payload_id` | `TEXT NOT NULL DEFAULT ''` | Optional payload id supplied by the publisher |
| `MsgPayloadType` | `msg_payload_type` | `BIGINT NOT NULL DEFAULT 0` | Hash of the payload type (murmurHash3), matching the `__type$` registry |
| `MsgPayload` | `msg_payload` | `BYTEA NOT NULL` | Serialized message payload |
| `MsgPayloadSize` | `msg_payload_size` | `INT NOT NULL DEFAULT 0` | Payload size in bytes |
| `MsgTraceId` | `msg_trace_id` | `UUID NOT NULL DEFAULT '{Guid.Empty}'` | Caller-supplied or generated trace id; non-empty for every row this version writes; `GetByTraceIdAsync` answers it from a tenant + window scan — the column has no dedicated index |
| `MsgSpanId` | `msg_span_id` | `BIGINT NOT NULL DEFAULT 0` | Parent SpanId |
| `MsgTraceFlags` | `msg_trace_flags` | `SMALLINT NOT NULL DEFAULT 0` | W3C trace flags |
| `MsgCreatedAt` | `msg_created_at` | `BIGINT NOT NULL DEFAULT 0` | Creation time (unix seconds); partition timestamp column |

The only message index is the primary key `(msg_seq, tenant_id, msg_part, msg_created_at)`. It supports cursor scans and joins to the task queue. PostgreSQL generates `msg_seq` during COPY. Keep the sequence at CACHE 1 and do not reset it.

#### Task queue (`outbox`)

| Property | Default name | Column definition | Description |
|---|---|---|---|
| `TaskId` | `task_id` | `BIGSERIAL NOT NULL` | Task surrogate id |
| `ConsumerGroup` | `consumer_group` | `TEXT NOT NULL` | Consumer group; second partitioning key |
| `TaskLockExpiresOn` | `task_lock_expires_on` | `BIGINT NOT NULL DEFAULT 0` | Lock TTL (unix seconds) — consumers competing with `SKIP LOCKED` skip rows whose lock is still valid |
| `TaskTransactId` | `task_transact_id` | `TEXT NOT NULL DEFAULT ''` | Transaction / correlation id of the worker processing the task |
| `MsgSeq` | `msg_seq` | `BIGINT NOT NULL` | Source message sequence |
| `MsgPart` | `msg_part` | `TEXT NOT NULL` | Message part (denormalized) |
| `TenantId` | `tenant_id` | `INT NOT NULL DEFAULT 0` | Tenant id; first partitioning key |
| `MsgPayloadId` | `msg_payload_id` | `TEXT NOT NULL DEFAULT ''` | Payload id (denormalized) |
| `MsgPayloadType` | `msg_payload_type` | `BIGINT NOT NULL DEFAULT 0` | Type hash (denormalized) |
| `MsgCreatedAt` | `msg_created_at` | `BIGINT NOT NULL DEFAULT 0` | Message creation time (denormalized) |
| `DeliveryId` | `delivery_id` | `BIGINT NOT NULL DEFAULT 0` | Id of the delivery record in `__log$` |
| `DeliveryAttempt` | `delivery_attempt` | `INT NOT NULL DEFAULT 0` | Delivery attempt counter |
| `DeliveryStatusCode` | `delivery_status_code` | `INT NOT NULL DEFAULT 0` | Delivery status code; `0` = `DeliveryStatusCode.Pending` |
| `DeliveryStatusMessage` | `delivery_status_message` | `TEXT NOT NULL DEFAULT ''` | Free-text status / error message |
| `ParentTaskId` | `parent_task_id` | `BIGINT NULL` | Immediate source ID of a manual replay, NULL for primary tasks |
| `DeliveryCreatedAt` | `delivery_created_at` | `BIGINT NOT NULL DEFAULT 0` | Time the delivery completed or was postponed (unix seconds) |
| `ErrorId` | `error_id` | `BIGINT NOT NULL DEFAULT 0` | Reference to the `__error$` row for permanent failures |
| `TaskCreatedAt` | `task_created_at` | `BIGINT NOT NULL DEFAULT 0` | Task creation time; partition timestamp column |

#### Delivery table (`__log$`) — 12 columns

| Property | Default name | Column definition | Description |
|---|---|---|---|
| `DeliveryId` | `delivery_id` | `BIGSERIAL NOT NULL` | Delivery record id |
| `DeliveryStatusCode` | `delivery_status_code` | `INT NOT NULL DEFAULT 0` | Final delivery status; `0` = `Pending` |
| `DeliveryStatusMessage` | `delivery_status_message` | `TEXT NOT NULL DEFAULT ''` | Status / error message |
| `MsgPayloadId` | `msg_payload_id` | `TEXT NOT NULL DEFAULT ''` | Payload id |
| `TenantId` | `tenant_id` | `INT NOT NULL DEFAULT 0` | Tenant; first partitioning key |
| `ConsumerGroup` | `consumer_group` | `TEXT NOT NULL` | Consumer group; second partitioning key |
| `TaskId` | `task_id` | `BIGINT NOT NULL DEFAULT 0` | Source task id |
| `TaskCreatedAt` | `task_created_at` | `BIGINT NOT NULL DEFAULT 0` | Task creation time |
| `TaskTransactId` | `task_transact_id` | `TEXT NOT NULL DEFAULT ''` | Worker transaction id |
| `TaskLockExpiresOn` | `task_lock_expires_on` | `BIGINT NOT NULL DEFAULT 0` | Lock TTL at delivery time |
| `ErrorId` | `error_id` | `BIGINT NOT NULL DEFAULT 0` | Reference to `__error$` if the delivery ended in a permanent error |
| `DeliveryCreatedAt` | `delivery_created_at` | `BIGINT NOT NULL DEFAULT 0` | Delivery creation time; partition timestamp column |

#### Error table (`__error$`) — 4 columns

| Property | Default name | Column definition | Description |
|---|---|---|---|
| `ErrorId` | `error_id` | `BIGINT NOT NULL` | Error record id |
| `ErrorType` | `error_type` | `TEXT NOT NULL` | Error type name |
| `ErrorMessage` | `error_message` | `TEXT NOT NULL DEFAULT ''` | Error message |
| `ErrorCreatedAt` | `error_created_at` | `BIGINT NOT NULL DEFAULT 0` | Creation time; partition timestamp column |

#### Type table (`__type$`) — 2 columns

| Property | Default name | Column definition | Description |
|---|---|---|---|
| `TypeId` | `type_id` | `BIGINT NOT NULL` | Type hash (murmurHash3) — primary key |
| `TypeName` | `type_name` | `TEXT NOT NULL` | Full type name |

#### Offsets (`__offset$`)

| Property | Default name | Column definition | Description |
|---|---|---|---|
| `ConsumerGroup` | `consumer_group` | `TEXT` (nullable) | Consumer group id — part of the primary key |
| `TenantId` | `tenant_id` | `INT NOT NULL DEFAULT 0` | Tenant — part of the primary key |
| `GroupOffsetSeq` | `group_offset_seq` | `BIGINT NOT NULL DEFAULT 0` | Live cursor (C2) — the last consumed `msg_seq`; read and advanced only via this column |
| `GroupUpdatedAt` | `group_updated_at` | `TIMESTAMP WITH TIME ZONE DEFAULT NOW()` | Last offset update |

### Fluent methods (`PgOutboxTableSettingsExtensions`)

| Method | Effect |
|---|---|
| `GetQualifiedMsgTableName()` / `GetQualifiedDeliveryTableName()` / `GetQualifiedTypeTableName()` / `GetQualifiedOffsetTableName()` / `GetQualifiedErrorTableName()` / `GetQualifiedTaskTableName()` | Return `"{DatabaseSchemaName}.\"{table}\""` for the corresponding table — exactly the form used in every generated SQL statement |
| `UseBaseTableName(string baseTableName)` | Renames **all six** tables from a single base name: task queue = `base`, message = `base__msg$`, delivery = `base__log$`, type = `base__type$`, offset = `base__offset$`, error = `base__error$`. Throws `ArgumentException` on null/whitespace |
| `UseBaseTableName(string schemaName, string baseTableName)` | Same as above plus sets `DatabaseSchemaName = schemaName`. Throws `ArgumentException` on null/whitespace schema |
| `WithSchema(string schemaName)` | Sets `DatabaseSchemaName` only. Throws `ArgumentNullException` on null/whitespace |
| `WithMsgTableName(string tableName)` | Renames only the message table |
| `WithDeliveryTableName(string tableName)` | Renames only the delivery table |
| `WithTypeTableName(string tableName)` | Renames only the type table |
| `WithOffsetTableName(string tableName)` | Renames only the offset table |
| `WithErrorTableName(string tableName)` | Renames only the error table |

All `With*TableName` overloads throw `ArgumentNullException` on null/whitespace. Note there is **no** fluent method to rename only the task queue table — use `UseBaseTableName(...)` (which sets the task queue name to the base name) or set the `TaskQueue.TableName` property directly.

### Example

```csharp
settings.TableSettings
    .UseBaseTableName("outbox")        // outbox, outbox__msg$, outbox__log$, outbox__type$, outbox__offset$, outbox__error$
    .WithSchema("my_outbox");

// per-table fill factors
settings.TableSettings.TaskQueue.FillFactor = 40;   // read-write — keep free space for updates
settings.TableSettings.Message.FillFactor = 100;    // append-only

// rename individual columns
settings.TableSettings.Message.Fields.MsgSeq = "seq";
settings.TableSettings.Message.Fields.MsgPayload = "payload_bytes";
```

## Replay schema

A fully initialized baseline in its own schema has seven tables excluding child partitions. Six belong to Outbox (Message, TaskQueue, Delivery, Error, Type and Offset). All managed RANGE trees in the schema share one maintenance table `__sa_partitions`. Only strict protection or TrackLosses enables `__sa_outbox_routes`. Configuring Lost retention alone leaves registration off.

This schema assumes a fresh database. All tasks use the same positive `task_id` sequence. Never reset it. A manual replay stores its immediate source ID in `parent_task_id` without a foreign key or index. The ID survives removal of the source partition.
