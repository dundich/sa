# SqlBuilder

[← Sa.Outbox.PostgreSql](../Readme.md)

**English** | [Русский](Readme-ru.md)

## Contents

- [Overview](#overview)
- [File structure](#file-structure)
- [Templates](#templates)
  - [Static templates (read-only, constant strings)](#static-templates-read-only-constant-strings)
  - [Dynamic templates (generated per-call)](#dynamic-templates-generated-per-call)
- [Parameter naming convention](#parameter-naming-convention)
- [DI registration](#di-registration)
- [Design notes](#design-notes)

## Overview

This folder holds the types responsible for generating and parameterising all SQL statements used by the PostgreSQL-backed outbox subsystem. Unlike the `Commands` folder (which translates high-level operations into concrete `NpgsqlCommand` calls), `SqlBuilder` owns the **SQL templates themselves** and the plumbing that makes them work at scale.

## File structure

| File | Responsibility |
|---|---|
| `SqlOutboxBuilder.cs` | SQL templates and the dynamic list of values for error inserts. |
| `SqlParam.cs` | Constants for named SQL parameters. |
| `Setup.cs` | DI extension method (`AddOutboxSqlBuilder`) that registers a keyed `SqlOutboxBuilder` per provider key. |

## Templates

All templates are built at construction time using column/table names resolved from `PgOutboxTableSettings`, so the resulting SQL is tailored to the consumer's schema layout.

### Static templates (read-only, constant strings)

| Field | Description |
|---|---|
| `SqlBulkMsgCopy` | Binary COPY-IN for bulk-inserting messages from STDIN |
| `SqlCreateTypeTable` | Creates the type lookup table if missing |
| `SqlSelectType` | Selects all rows from the type table |
| `SqlInsertType` | Inserts a new type row with `ON CONFLICT DO NOTHING` |
| `SqlCreateOffsetTable` | Creates the table with the BIGINT cursor `group_offset_seq`. |
| `SqlSelectOffset` / `SqlUpdateOffset` / `SqlInitOffset` | Read, advance and initialize the cursor. |
| `SqlLockOffset` | Locks the group cursor and reads the sequence and active publisher bounds. |
| `SqlSharedPublish` / `SqlLockPublishPart` | Register a pre-COPY mark or lock the part exclusively for an external transaction. |
| `SqlCheckIdle` | Checks for messages and rentable tasks after three empty rents. Verifies the cached bound and group offset without advancing either. |
| `SqlTaskFloor` | Refreshes the group bound and checks cached IDs up to `MaxCachedRetryIds` (default 64). |
| `SqlLockAndSelectWithRetries` | Checks old IDs and fills the remaining slots from the main range. |
| `SqlLockAndSelect` | CTE-based lock-and-fetch: selects pending/recoverable tasks, marks them `Processing`, joins with the message table, and returns payloads. Uses `FOR UPDATE SKIP LOCKED` for safe concurrent consumption. Selects and returns available tasks in ascending `task_id` order within each batch. |
| `SqlExtendDelivery` | Extends the lock TTL on a currently-processing task |
| `SqlExtendDuringRelease` | Renews available rows during ACK with `FOR NO KEY UPDATE SKIP LOCKED`. This avoids waiting on rows that ACK may lock in a different order. The ACK row count still determines ownership. |
| `SqlLoadConsumerGroup` | Copies `msg_seq` into tasks and returns the count and maximum sequence. |
| `SqlResolveDateFloor` | Resolve `WithMinOffset` within one tenant and part. Use the first qualifying `msg_seq` minus one, falling back to the local maximum or 0. |
| `SqlFinishDelivery` | Expands arrays with `unnest`, inserts log rows and updates leased tasks. Matches the full task key including `task_created_at` and verifies ownership and status. |

### Dynamic templates (generated per-call)

| Method | Description |
|---|---|
| `SqlError(int count)` | Generates multi-row error insert statements parametrised by count |

The error insert uses a `StringBuilder` with initial capacity `count * 48`. The command caches the resulting SQL by chunk length.

## Parameter naming convention

Five queries use PostgreSQL positional parameters. Commands add unnamed, typed parameters in numeric order.

- `SqlLoadConsumerGroup` — `$1`…`$10` (the optional date floor in `$10` is typed as `bigint` even when null).
- `SqlCheckIdle` — `$1`…`$10` (`$8` — `bigint[]`, `$9` — `oid`).
- `SqlTaskFloor` — `$1`…`$6`.
- `SqlLockAndSelectWithRetries` — `$1`…`$11` (`$11` — `bigint[]`).
- `SqlLockAndSelect` — `$1`…`$10` (`$10` sets the lower bound on `task_id`).
- `SqlFinishDelivery` — `$1`…`$8` for arrays and `$9`…`$12` for shared values.

The table lists examples of named parameters from `SqlParam`.

| Constant | Placeholder | Meaning |
|---|---|---|
| `TenantId` | `@tnt` | Tenant identifier |
| `ConsumerGroupId` | `@gr` | Consumer group identity |
| `MsgPart` | `@prt` | Message partition/part index |
| `TypeId` / `TypeName` | `@tp_id` / `@tp_nm` | Type registry key and name |
| `WindowFrom` / `WindowTo` | `@win_from` / `@win_to` | Window boundaries |
| `NowDate` | `@now` | Server-side `NOW()` substitute |
| `TransactId` | `@trn` | Transaction/session identifier |
| `Offset` | `@offset` | `msg_seq` cursor position (BIGINT, database-assigned insertion order) |
| `Limit` | `@lim` | Max rows per batch |
| `LockOffset` | `@lck_id` | Advisory-lock numeric ID |
| `LockExpiresOn` | `@lck_on` | Lock expiry timestamp |
| `StatusMessage` | `@st_m` | Delivery outcome text |
| `CreatedAt` | `@cr_at` | Row creation timestamp |
| `PayloadId` | `@p_id` | Message payload identifier |
| `TaskId` | `@tsk` | Task queue primary key |
| `ErrorId` | `@err_id` | Error record identifier |

## DI registration

`Setup.AddOutboxSqlBuilder` registers one thing per provider key:

- a keyed singleton `SqlOutboxBuilder`, built from that key's `PgOutboxTableSettings` (the key is the
  outbox scope key, so two providers keep their own table names and templates).

## Design notes

- **ACK** uses the same SQL for every batch. Eight typed arrays have exactly one element per row. Four scalar parameters are shared by all rows.
- **Advisory locking** — Offset writes are serialised via `pg_advisory_xact_lock` to prevent race conditions without heavy table-level locks.
- The only message index is the primary key `(msg_seq, tenant_id, msg_part, msg_created_at)`. It supports cursor scans and joins to the task queue. PostgreSQL generates `msg_seq` during COPY. Keep the sequence at CACHE 1 and do not reset it.
- **SKIP LOCKED** — Task selection uses PostgreSQL's `FOR UPDATE SKIP LOCKED` to allow multiple consumers to safely compete for work.
- **ON CONFLICT DO NOTHING** — Idempotent inserts protect against duplicate processing on retries.
- **Schema-aware templates** — Every template resolves table/column names from `PgOutboxTableSettings` at construction time, so no string concatenation happens at runtime.
