# Tables and partitions

[← Sa.Outbox.PostgreSql](Readme.md) · [Русский](Storage-ru.md)

## Database Architecture

```
📂 my_outbox (schema)
├── 📄 outbox__msg$      — Source messages (read-only, binary COPY)
├── 📄 outbox            — Task queue (read-write, SKIP LOCKED)
├── 📄 outbox__log$      — Delivery history (read-only)
├── 📄 outbox__error$    — Permanent errors (read-only)
├── 📄 outbox__type$     — Type ↔ hash registry (read-only)
└── 📄 outbox__offset$   — Consumer group offsets (advisory lock)
```

### Under the hood

| Mechanism | What it solves |
|---|---|
| **`msg_seq` (BIGSERIAL)** | Database-assigned insertion order, and **the** consumption cursor (`__offset$.group_offset_seq`). Denormalised into the task table so `RETURNING msg_seq` advances the cursor in the same statement |
| **BINARY COPY** | Maximum throughput for bulk message insertion |
| **SKIP LOCKED** | Multiple workers safely compete for tasks — and only for tasks. On the single cursor row "skip" would mean reporting an empty queue while a backlog exists |
| **Advisory Locks** | Offset coordination per `(consumer group, tenant)` |
| **Read boundary** | Concurrent publishers mark the sequence value before COPY. The loader caps its scan at the earliest active mark for `(tenant, part)`. |
| Message PK | The only message index is the primary key `(msg_seq, tenant_id, msg_part, msg_created_at)`. It supports cursor scans and joins to the task queue. PostgreSQL generates `msg_seq` during COPY. Keep the sequence at CACHE 1 and do not reset it. |
| **Daily partitions** | Pruning keeps one poll on a few leaves, and retention is a `DROP PARTITION` (indexes leave with the leaf) instead of a `DELETE` |
| **murmurHash3** | Compact type identification cached in `__type$` — see [`TypeResolve/Readme.md`](TypeResolve/Readme.md) |
| **SqlCacheSplitter** | Splits large multi-row INSERT/UPDATE statements into chunks up to the shared `DefaultMaxLen` (1024) — see [`SqlBuilder/Readme.md`](SqlBuilder/Readme.md) and [`Commands/Readme.md`](Commands/Readme.md) |

## Concurrent publication

Before `COPY`, the provider takes two shared transaction locks. One identifies the tenant and part. The other encodes the current sequence value in a negative `bigint` key. Both disappear at transaction end. Caller-owned transactions retain an exclusive part lock.

The loader locks the group cursor, reads the sequence high watermark, then groups marks from `pg_locks` by PID. The next `READ COMMITTED` statement reads through the smaller bound. Only materialized tasks advance the cursor. A poll can return empty while an earlier transaction is open even if later messages have committed. Rollbacks can leave gaps.

Drain old loaders before upgrading. All publishers must use the provider protocol. Direct inserts and sequence resets can invalidate the boundary. Grant sequence read access to the application role. The loader rejects caching above one, cycling, a nonpositive increment or a nonpositive minimum. Keep the original `BIGSERIAL` settings from database creation.
