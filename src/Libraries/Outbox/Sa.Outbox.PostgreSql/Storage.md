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
| **UUID v7 message id** | Application-minted id, used as the join key between `__msg$` and the task queue. Deliberately **not** used for ordering: it comes from application clocks, which skew and get backdated |
| **BINARY COPY** | Maximum throughput for bulk message insertion |
| **SKIP LOCKED** | Multiple workers safely compete for tasks — and only for tasks. On the single cursor row "skip" would mean reporting an empty queue while a backlog exists |
| **Advisory Locks** | Offset coordination per `(consumer group, tenant)` |
| **PublishBatchAsync lock** | `pg_advisory_xact_lock` per `(tenant, part)` around the COPY — makes `msg_seq` order equal commit order, so the `max(msg_seq)` cursor cannot pass a row that is still committing |
| **Cursor index** | `(msg_seq)` on `__msg$` — turns the loader's cursor read into an index range scan instead of a Seq Scan of the whole lookback window (measured 56.8 ms → 0.166 ms on 7 × 40k rows) |
| **Daily partitions** | Pruning keeps one poll on a few leaves, and retention is a `DROP PARTITION` (indexes leave with the leaf) instead of a `DELETE` |
| **murmurHash3** | Compact type identification cached in `__type$` — see [`TypeResolve/Readme.md`](TypeResolve/Readme.md) |
| **SqlCacheSplitter** | Splits large multi-row INSERT/UPDATE statements into chunks up to the shared `DefaultMaxLen` (1024) — see [`SqlBuilder/Readme.md`](SqlBuilder/Readme.md) and [`Commands/Readme.md`](Commands/Readme.md) |
