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
| `SqlCreateOffsetTable` | Creates the offset tracking table if missing — carries both the legacy `group_offset` (UUID v7, kept for rolling upgrades, dropped by a later contract version) and the live `group_offset_seq` (BIGINT `msg_seq` cursor) |
| `SqlSelectOffset` / `SqlUpdateOffset` / `SqlInitOffset` | Read / advance / lazily create the consumer-group offset. All three operate on `group_offset_seq` — the legacy UUID column is never read by this version. Offset creation is `INSERT ... ON CONFLICT DO NOTHING`, so `SqlInitOffset` covers both insert and no-op — a separate `SqlInsertOffset` existed once and was removed as dead code (it was also syntactically broken: a stray second `;`, which Npgsql would reject as `42601`) |
| `SqlLockOffset` | Advisory lock (`pg_advisory_xact_lock`) for serialising offset writes |
| `SqlLockAndSelect` | CTE-based lock-and-fetch: selects pending/recoverable tasks, marks them `Processing`, joins with the message table, and returns payloads. Uses `FOR UPDATE SKIP LOCKED` for safe concurrent consumption |
| `SqlExtendDelivery` | Extends the lock TTL on a currently-processing task |
| `SqlLoadConsumerGroup` | Bulk-inserts tasks from the message table into the task queue, returning copied-row count plus the max `msg_seq` of the inserted rows — the new consumption cursor (C2). ORDER BY / WHERE / RETURNING all live on `msg_seq`, never on the v7 id |
| `SqlResolveMsgIdFloor` / `SqlResolveDateFloor` | Resolve `WithMinOffset` within one tenant and part. Use the first qualifying `msg_seq` minus one, falling back to the local maximum or 0. |
| `SqlAddMsgSeqColumnToMsgTable` / `SqlAddMsgSeqColumnToTaskTable` / `SqlAddGroupOffsetSeqColumnToOffsetTable` | Idempotent C14-style upgrade hooks (`ADD COLUMN IF NOT EXISTS`, run from the Partitional post-hook on every migration pass): bring an existing deployment's schema up to the C2 shape. They only add columns — cursor *values* are translated by `SqlTranslateLegacyCursors` |
| `SqlTranslateLegacyCursors` | When a legacy cursor needs translation, migration waits for active publications to finish and blocks new COPY operations until the transaction ends. The one data step, run from the offset table's post-hook after `SqlAddGroupOffsetSeqColumnToOffsetTable`: turns a pre-C2 UUID cursor into `msg_seq` space — `min(msg_seq)` of the messages above `group_offset`, minus one, or the tenant's `max(msg_seq)` when nothing sorts above it. Guarded by `group_offset_seq = 0 AND group_offset <> empty`, so it is a no-op on a fresh or already-translated database and re-runs only while a group's live cursor is still `0`. Conservative: duplicates possible, never a skip. The legacy column is only read |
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
- **Cursor on `msg_seq`, not on the v7 id (C2)** — `msg_id` is minted by application clocks, so a skewed or backdated clock can make a new message sort *below* an already-advanced cursor; `msg_id > @offset` would skip it forever. `msg_seq` (BIGSERIAL) is assigned by the database at COPY time, so "newer row" and "larger seq" are the same thing by construction and the cursor can never pass a not-yet-inserted row. The legacy UUID `group_offset` stays in the offset table for rolling upgrades and is dropped by a later contract version.
- **SKIP LOCKED** — Task selection uses PostgreSQL's `FOR UPDATE SKIP LOCKED` to allow multiple consumers to safely compete for work.
- **ON CONFLICT DO NOTHING** — Idempotent inserts protect against duplicate processing on retries.
- **Schema-aware templates** — Every template resolves table/column names from `PgOutboxTableSettings` at construction time, so no string concatenation happens at runtime.
