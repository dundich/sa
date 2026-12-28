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
| `SqlOutboxBuilder.cs` | Core class holding every SQL template string plus helper methods for dynamic value-list generation (error inserts, delivery inserts); sizes its `StringBuilder` from the row count. |
| `SqlParam.cs` | Static class with named constants for every SQL parameter placeholder (e.g. `@tnt`, `@gr`, `@frm`). Ensures consistency across all queries. |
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
| `SqlLockOffset` | Advisory lock (`pg_advisory_xact_lock`) for serialising offset writes |
| `SqlLockAndSelect` | CTE-based lock-and-fetch: selects pending/recoverable tasks, marks them `Processing`, joins with the message table, and returns payloads. Uses `FOR UPDATE SKIP LOCKED` for safe concurrent consumption |
| `SqlExtendDelivery` | Extends the lock TTL on a currently-processing task |
| `SqlLoadConsumerGroup` | Copies `msg_seq` into tasks and returns the count and maximum sequence. |
| `SqlResolveDateFloor` | Resolve `WithMinOffset` within one tenant and part. Use the first qualifying `msg_seq` minus one, falling back to the local maximum or 0. |
| `SqlAddTraceIdColumnToMsgTable` | Idempotent upgrade for `msg_trace_id`, `msg_span_id`, `msg_trace_flags` — adds the columns to an existing message table (no index — the trace lookup is bounded by tenant + window, see the `__msg$` index rule in Bulk/Readme). Publishing and delivery wait for the Partitional migration in automatic mode |

### Dynamic templates (generated per-call)

| Method | Description |
|---|---|
| `SqlError(int count)` | Generates multi-row error insert statements parametrised by count |
| `SqlFinishDelivery(int count)` | Completes a delivery batch: inserts log rows, then updates the corresponding task records |

Both dynamic methods allocate a right-sized `StringBuilder` (no pool: renting and returning one measured more expensive than `new` for these shapes).

## Parameter naming convention

Every parameter follows a short mnemonic alias stored in `SqlParam`:

| Constant | Placeholder | Meaning |
|---|---|---|
| `TenantId` | `@tnt` | Tenant identifier |
| `ConsumerGroupId` | `@gr` | Consumer group identity |
| `MsgPart` | `@prt` | Message partition/part index |
| `TypeId` / `TypeName` | `@tp_id` / `@tp_nm` | Type registry key and name |
| `FromDate` / `ToDate` | `@frm` / `@to` | Time-range boundaries |
| `NowDate` | `@now` | Server-side `NOW()` substitute |
| `TransactId` | `@trn` | Transaction/session identifier |
| `Offset` | `@offset` | `msg_seq` cursor position (BIGINT, database-assigned insertion order) |
| `Limit` | `@lim` | Max rows per batch |
| `LockOffset` | `@lck_id` | Advisory-lock numeric ID |
| `LockExpiresOn` | `@lck_on` | Lock expiry timestamp |
| `StatusCode` / `StatusMessage` | `@st_c` / `@st_m` | Delivery outcome code and text |
| `CreatedAt` | `@cr_at` | Row creation timestamp |
| `PayloadId` | `@p_id` | Message payload identifier |
| `TaskId` | `@tsk` | Task queue primary key |
| `TaskCreatedAt` | `@tsk_at` | Task record creation time |
| `ErrorId` | `@err_id` | Error record identifier |

## DI registration

`Setup.AddOutboxSqlBuilder` registers one thing per provider key:

- a keyed singleton `SqlOutboxBuilder`, built from that key's `PgOutboxTableSettings` (the key is the
  outbox scope key, so two providers keep their own table names and templates).

There is no `ObjectPool` registration: dynamic builders size a plain `StringBuilder` from the row
count (`count * 48` / `count * 96`), which measured cheaper than pool rent/return for these shapes.

## Design notes

- **Right-sized StringBuilder** — Dynamic multi-row value lists (errors, deliveries) allocate a `StringBuilder` sized from the row count instead of renting one from a pool.
- **Advisory locking** — Offset writes are serialised via `pg_advisory_xact_lock` to prevent race conditions without heavy table-level locks.
- The only message index is the primary key `(msg_seq, tenant_id, msg_part, msg_created_at)`. It supports cursor scans and joins to the task queue. PostgreSQL generates `msg_seq` during COPY. Keep the sequence at CACHE 1 and do not reset it.
- **SKIP LOCKED** — Task selection uses PostgreSQL's `FOR UPDATE SKIP LOCKED` to allow multiple consumers to safely compete for work.
- **ON CONFLICT DO NOTHING** — Idempotent inserts protect against duplicate processing on retries.
- **Schema-aware templates** — Every template resolves table/column names from `PgOutboxTableSettings` at construction time, so no string concatenation happens at runtime.
