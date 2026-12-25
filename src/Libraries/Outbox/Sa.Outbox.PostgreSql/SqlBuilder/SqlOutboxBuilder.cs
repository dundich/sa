using Sa.Outbox.Delivery;
using Sa.Outbox.PostgreSql.Configuration;
using Sa.Outbox.PostgreSql.Tracking;
using System.Text;

namespace Sa.Outbox.PostgreSql.SqlBuilder;

/// <summary>
/// Provides SQL query templates for working with PostgreSQL outbox tables.
/// </summary>
/// <remarks>
/// Registered as a singleton (SqlBuilder/Setup.cs). Every template is an instance field built in
/// the constructor from the table settings — a scoped or transient registration would rebuild
/// ~20 string templates on every resolve. Changing the registration requires first making the
/// templates static and keyed by (schema, table) names. (M9)
/// </remarks>
internal sealed class SqlOutboxBuilder(
    PgOutboxTableSettings settings)
{
    internal PgOutboxTableSettings TableSettings => settings;

    private static readonly string LockAndSelectStatusCodes =
        $"{(int)DeliveryStatusCode.Pending}," +
        $"{(int)DeliveryStatusCode.Processing}," +
        $"{(int)DeliveryStatusCode.Postpone}," +
        $"{(int)DeliveryStatusCode.Retry}," +
        $"{(int)DeliveryStatusCode.Warn}";


    public readonly string SqlBulkMsgCopy =
$"""
COPY {settings.GetQualifiedMsgTableName()} (
  {settings.Message.Fields.MsgId},
  {settings.Message.Fields.TenantId},
  {settings.Message.Fields.MsgPart},
  {settings.Message.Fields.MsgPayloadId},
  {settings.Message.Fields.MsgTraceId},
  {settings.Message.Fields.MsgSpanId},
  {settings.Message.Fields.MsgTraceFlags},
  {settings.Message.Fields.MsgPayloadType},
  {settings.Message.Fields.MsgPayload},
  {settings.Message.Fields.MsgPayloadSize},
  {settings.Message.Fields.MsgCreatedAt}
)
FROM STDIN (FORMAT BINARY)
;
""";
    // NB: msg_seq is deliberately NOT in the COPY column list. It is BIGSERIAL — the database
    // assigns insertion order via the column DEFAULT (nextval) for every unlisted column, so
    // the sequence is what orders the cursor. The app must never supply msg_seq: a v7 id can
    // sort "in the past" relative to an already-advanced cursor (skewed clocks, backdating),
    // which is exactly the C2 message-loss the column exists to make impossible.



    // NB: the WHERE of `locked_tasks` must stay in sync with the WHERE of the final
    // SELECT ... JOIN. If a row is locked + flipped to Processing here but filtered out
    // there, the task is stranded in Processing with no delivery record and no payload
    // handed to the consumer. `msg_created_at` is denormalized in the task table, so the
    // message-side predicate can be mirrored here.
    //
    // NB: date parameter semantics. These three placeholders used to be `@frm` / `@to` / `@now`
    // and were shared with queries that meant something different by them. Current meanings:
    //
    //   @win_from  lower bound of the window this batch is drawn from (task and message side).
    //   @rty_at    a task is re-rentable only if its lock expired *before* this instant. Fed
    //              `now - BatchingWindow`, not `now` — that widening is deliberate, it is what
    //              makes an un-backoffed `Warn` wait out the batching window instead of retrying
    //              immediately (see Sa.Outbox/Delivery/Readme §4). Do not "fix" this to @now.
    //   @now       wall clock at call time.
    //
    // By contrast `@frm` in SqlExtendDelivery / SqlFinishDelivery is a *lookback* floor, and
    // `@now` in SqlLoadConsumerGroup is the value stamped as task_created_at. Same constants,
    // different meanings — which is exactly why the window parameters got their own names.
    public readonly string SqlLockAndSelect =
$"""
WITH locked_tasks AS (
  SELECT
    t.{settings.TaskQueue.Fields.TaskId},
    t.{settings.TaskQueue.Fields.TenantId},
    t.{settings.TaskQueue.Fields.ConsumerGroup},
    t.{settings.TaskQueue.Fields.TaskCreatedAt},
    t.{settings.TaskQueue.Fields.MsgId}
  FROM {settings.GetQualifiedTaskTableName()} t
  WHERE
    t.{settings.TaskQueue.Fields.TenantId} = {SqlParam.TenantId}
    AND t.{settings.TaskQueue.Fields.ConsumerGroup} = {SqlParam.ConsumerGroupId}
    AND {RentalWindow(settings)}
    AND t.{settings.TaskQueue.Fields.MsgCreatedAt} <= {SqlParam.RetryAfter}
    AND t.{settings.TaskQueue.Fields.DeliveryStatusCode} IN (
      {LockAndSelectStatusCodes}
    )
    AND t.{settings.TaskQueue.Fields.TaskLockExpiresOn} < {SqlParam.RetryAfter}
    AND t.{settings.TaskQueue.Fields.MsgPart} = {SqlParam.MsgPart}
    AND t.{settings.TaskQueue.Fields.MsgPayloadType}={SqlParam.TypeId}
  ORDER BY t.{settings.TaskQueue.Fields.TaskId}
  LIMIT {SqlParam.Limit}
  FOR UPDATE SKIP LOCKED
),
updated_tasks AS (
  UPDATE {settings.GetQualifiedTaskTableName()} t
  SET
    {settings.TaskQueue.Fields.DeliveryStatusCode} = {(int)DeliveryStatusCode.Processing},
    {settings.TaskQueue.Fields.TaskTransactId} = {SqlParam.TransactId},
    {settings.TaskQueue.Fields.TaskLockExpiresOn} = {SqlParam.LockExpiresOn}
  FROM locked_tasks nt
  WHERE
    t.{settings.TaskQueue.Fields.TaskId} = nt.{settings.TaskQueue.Fields.TaskId}
    AND t.{settings.TaskQueue.Fields.TaskCreatedAt} = nt.{settings.TaskQueue.Fields.TaskCreatedAt}
    AND t.{settings.TaskQueue.Fields.TenantId} = nt.{settings.TaskQueue.Fields.TenantId}
    AND t.{settings.TaskQueue.Fields.ConsumerGroup} = nt.{settings.TaskQueue.Fields.ConsumerGroup}
  RETURNING
    t.{settings.TaskQueue.Fields.TaskId},
    t.{settings.TaskQueue.Fields.TenantId},
    t.{settings.TaskQueue.Fields.ConsumerGroup},
    t.{settings.TaskQueue.Fields.MsgId},
    t.{settings.TaskQueue.Fields.MsgSeq},
    t.{settings.TaskQueue.Fields.MsgPart},
    t.{settings.TaskQueue.Fields.MsgPayloadId},
    t.{settings.TaskQueue.Fields.MsgPayloadType},
    t.{settings.TaskQueue.Fields.MsgCreatedAt},
    t.{settings.TaskQueue.Fields.DeliveryId},
    t.{settings.TaskQueue.Fields.DeliveryAttempt},
    t.{settings.TaskQueue.Fields.DeliveryStatusCode},
    t.{settings.TaskQueue.Fields.DeliveryStatusMessage},
    t.{settings.TaskQueue.Fields.DeliveryCreatedAt},
    t.{settings.TaskQueue.Fields.ErrorId},
    t.{settings.TaskQueue.Fields.TaskCreatedAt}
)
SELECT
  ut.*,
  m.{settings.Message.Fields.MsgId} IS NULL AS missing_original,
  m.{settings.Message.Fields.MsgPayload},
  m.{settings.Message.Fields.MsgTraceId},
  m.{settings.Message.Fields.MsgSpanId},
  m.{settings.Message.Fields.MsgTraceFlags}
FROM updated_tasks ut
LEFT JOIN {settings.GetQualifiedMsgTableName()} m
  ON ut.{settings.TaskQueue.Fields.MsgId} = m.{settings.Message.Fields.MsgId}
  AND m.{settings.Message.Fields.TenantId} = {SqlParam.TenantId}
  AND m.{settings.Message.Fields.MsgPart} = {SqlParam.MsgPart}
  AND m.{settings.Message.Fields.MsgCreatedAt}=ut.{settings.TaskQueue.Fields.MsgCreatedAt}
  AND m.{settings.Message.Fields.MsgPayloadType}={SqlParam.TypeId}

ORDER BY ut.{settings.TaskQueue.Fields.TaskId}
""";


    // NB: no `task_lock_expires_on > now` guard here, deliberately — ownership of a rented batch
    // is `task_transact_id` (+ status Processing), not the clock. The old guard was a false
    // negative generator: the column stores unix *seconds*, so any LockDuration below a second
    // truncates to "now" and the UPDATE matched nothing — every renewal of a sub-second lease
    // silently did nothing while the consumer kept working. With the guard gone, `0 rows` from
    // this statement means exactly one thing: the rows were re-rented by another worker (the
    // transact id was overwritten), which DeliveryTenant reports as a lost lock.
    public readonly string SqlExtendDelivery =
$"""
UPDATE {settings.GetQualifiedTaskTableName()}
SET {settings.TaskQueue.Fields.TaskLockExpiresOn}={SqlParam.LockExpiresOn}
WHERE
  {settings.TaskQueue.Fields.TenantId}={SqlParam.TenantId}
  AND {settings.TaskQueue.Fields.ConsumerGroup}={SqlParam.ConsumerGroupId}
  AND ({settings.TaskQueue.Fields.TaskCreatedAt}>={SqlParam.FromDate} OR {settings.TaskQueue.Fields.TaskId}<0)
  AND {settings.TaskQueue.Fields.DeliveryStatusCode}={(int)DeliveryStatusCode.Processing}
  AND {settings.TaskQueue.Fields.TaskTransactId}={SqlParam.TransactId}
  AND {settings.TaskQueue.Fields.MsgPayloadType}={SqlParam.TypeId}
""";


    public readonly string SqlCreateTypeTable =
$"""
CREATE TABLE IF NOT EXISTS {settings.GetQualifiedTypeTableName()}
(
  {settings.Type.Fields.TypeId} BIGINT NOT NULL,
  {settings.Type.Fields.TypeName} TEXT NOT NULL,
  CONSTRAINT {$"pk_{settings.Type.TableName}".QuoteDerivedIdentifier()} PRIMARY KEY ({settings.Type.Fields.TypeId})
)
;
""";


    public readonly string SqlSelectType = $"SELECT * FROM {settings.GetQualifiedTypeTableName()}";

    public readonly string SqlSelectTypeById = $"""
SELECT * FROM {settings.GetQualifiedTypeTableName()}
WHERE {settings.Type.Fields.TypeId}={SqlParam.TypeId}
;
""";


    // A tenant may have pending work but no live messages after retention.
    public readonly string SqlSweepTargets = $"""
SELECT DISTINCT {settings.TaskQueue.Fields.TenantId}, {settings.TaskQueue.Fields.ConsumerGroup}
FROM {settings.GetQualifiedTaskTableName()}
WHERE {settings.TaskQueue.Fields.ConsumerGroup}=ANY(@groups)
  AND {settings.TaskQueue.Fields.DeliveryStatusCode} IN ({LockAndSelectStatusCodes})
  AND {settings.TaskQueue.Fields.TaskLockExpiresOn}<{SqlParam.CreatedAt}
""";

    // NB: `DISTINCT`, not a window function. The `ROW_NUMBER() OVER (PARTITION BY tenant_id)`
    // version had to materialize and sort one row per message before the outer filter threw
    // all but one away, so this query was the one place in the module where the *server's*
    // memory grew with the size of the outbox rather than with the number of tenants. The
    // message table is LIST-partitioned by (tenant_id, msg_part), so the aggregate collapses
    // over the partition key. No ORDER BY is promised by either form, and none is relied on:
    // DeliveryProcessor iterates the tenant set in whatever order it arrives.
    public readonly string SqlSelectTenant =
$"""
SELECT DISTINCT {settings.Message.Fields.TenantId}
FROM {settings.GetQualifiedMsgTableName()}
""";


    public readonly string SqlInsertType =
$"""
INSERT INTO {settings.GetQualifiedTypeTableName()}
  ({settings.Type.Fields.TypeId},{settings.Type.Fields.TypeName})
VALUES
  ({SqlParam.TypeId},{SqlParam.TypeName})
ON CONFLICT DO NOTHING
;
""";


    public readonly string SqlCreateOffsetTable =
$"""
CREATE TABLE IF NOT EXISTS {settings.GetQualifiedOffsetTableName()}
(
  {settings.Offset.Fields.ConsumerGroup} TEXT,
  {settings.Offset.Fields.TenantId} INT NOT NULL DEFAULT 0,
  {settings.Offset.Fields.GroupOffset} UUID NOT NULL DEFAULT '{Guid.Empty}', -- legacy cursor, kept for rolling upgrades; dropped by a later contract version
  {settings.Offset.Fields.GroupOffsetSeq} BIGINT NOT NULL DEFAULT 0, -- live cursor: msg_seq (C2)
  {settings.Offset.Fields.GroupUpdatedAt} TIMESTAMP WITH TIME ZONE DEFAULT NOW(),
  CONSTRAINT {$"pk_{settings.Offset.TableName}".QuoteDerivedIdentifier()} PRIMARY KEY ({settings.Offset.Fields.ConsumerGroup},{settings.Offset.Fields.TenantId})
)
;
""";


    public readonly string SqlSelectOffset =
$"""
SELECT {settings.Offset.Fields.GroupOffsetSeq}
FROM {settings.GetQualifiedOffsetTableName()}
WHERE
  {settings.Offset.Fields.ConsumerGroup}={SqlParam.ConsumerGroupId}
  AND {settings.Offset.Fields.TenantId}={SqlParam.TenantId}
;
""";


    // Automatic, conservative translation of a pre-C2 UUID cursor into msg_seq space, run from the
    // migration post-hook. The live cursor becomes (min msg_seq among the messages the old binaries
    // had NOT yet materialized) - 1: every message with msg_id > group_offset therefore stays at or
    // above the boundary, so none can be skipped even when the historical msg_id order differs from
    // the database-assigned msg_seq order (skewed/backdated application clocks). The price is
    // duplicates, never loss — messages the old cursor had already passed but that were written
    // physically later are delivered again, which is allowed by the at-least-once contract. When the
    // two orders agree, the result is the exact boundary the old cursor had (sequence gaps from
    // rolled-back transactions are skipped).
    //
    // "Only when necessary": the WHERE clause matches a row only while the live cursor is still at
    // its DEFAULT 0 and the legacy UUID cursor is non-empty. The first successful pass moves the
    // cursor above 0 and later passes match nothing. A group whose translation is legitimately 0 —
    // its legacy cursor sorts below the first message ever inserted, e.g. an unstarted group
    // initialized with a floor — keeps matching, so the statement runs again on every migration
    // pass until that group advances its cursor. That re-run is a scan of the tenant's message
    // partitions, not a point lookup: bounded, but not free. The legacy column is left untouched:
    // old binaries may still be running during a rolling upgrade.
    public readonly string SqlTranslateLegacyCursors =
$"""
DO $outbox_cursor_upgrade$
BEGIN
  IF EXISTS (
    SELECT 1
    FROM information_schema.columns
    WHERE table_schema = '{QuoteLiteral(settings.DatabaseSchemaName)}'
      AND table_name = '{QuoteLiteral(settings.Message.TableName)}'
      AND column_name = '{QuoteLiteral(settings.Message.Fields.MsgSeq)}')
  AND EXISTS (
    SELECT 1 FROM {settings.GetQualifiedOffsetTableName()}
    WHERE {settings.Offset.Fields.GroupOffsetSeq}=0
      AND {settings.Offset.Fields.GroupOffset}<>'{Guid.Empty}')
  THEN
    -- COPY targets the parent. Drain writers before UPDATE takes its READ COMMITTED snapshot:
    -- sequence numbers are allocated before commit, and different parts commit independently.
    LOCK TABLE ONLY {settings.GetQualifiedMsgTableName()} IN SHARE MODE;
    UPDATE {settings.GetQualifiedOffsetTableName()} o
    SET {settings.Offset.Fields.GroupOffsetSeq} = COALESCE((
      SELECT COALESCE(
        MIN(m.{settings.Message.Fields.MsgSeq})
          FILTER (WHERE m.{settings.Message.Fields.MsgId}>o.{settings.Offset.Fields.GroupOffset}) - 1,
        MAX(m.{settings.Message.Fields.MsgSeq}),
        0)
      FROM {settings.GetQualifiedMsgTableName()} m
      WHERE m.{settings.Message.Fields.TenantId}=o.{settings.Offset.Fields.TenantId}),
    0)
    WHERE {settings.Offset.Fields.GroupOffsetSeq}=0
      AND {settings.Offset.Fields.GroupOffset}<>'{Guid.Empty}'
    ;
  END IF;
END
$outbox_cursor_upgrade$;
""";


    public readonly string SqlUpdateOffset = $"""
UPDATE {settings.GetQualifiedOffsetTableName()}
SET
  {settings.Offset.Fields.GroupOffsetSeq}={SqlParam.Offset},
  {settings.Offset.Fields.GroupUpdatedAt}=NOW()
WHERE
  {settings.Offset.Fields.ConsumerGroup}={SqlParam.ConsumerGroupId}
  AND {settings.Offset.Fields.TenantId}={SqlParam.TenantId}
;
""";


    public readonly string SqlInitOffset = $"""
INSERT INTO {settings.GetQualifiedOffsetTableName()}
  ({settings.Offset.Fields.ConsumerGroup},{settings.Offset.Fields.TenantId},{settings.Offset.Fields.GroupOffsetSeq})
VALUES
  ({SqlParam.ConsumerGroupId},{SqlParam.TenantId},{SqlParam.Offset})
ON CONFLICT ({settings.Offset.Fields.ConsumerGroup},{settings.Offset.Fields.TenantId}) DO NOTHING
;
""";


    public readonly string SqlLockOffset = $"SELECT pg_advisory_xact_lock(@lck_id);";


    // Publish-side lock: serializes the publishes of one (tenant, part) so that msg_seq order equals
    // commit order inside it.
    //
    // Why it is needed: msg_seq is allocated by nextval at COPY time, but the row becomes visible at
    // COMMIT. Without the lock two publishers can interleave as "A takes 1..100 and commits late,
    // B takes 101..200 and commits early"; the loader then sees B, advances the group cursor to 200,
    // and A's rows — already below the cursor — are never delivered. Measured on 8 parallel
    // publishers with batch 1024 and a caught-up consumer: 1.2–7 % of all rows lost, scaling with
    // batch × writers. With the lock the sequence is only handed out under it, so a lower seq can no
    // longer commit after a higher one.
    //
    // The cost is serialization *within* a part, which is free here: measured 8 writers into one leaf
    // (41 914 rows/s) vs into 8 different leaves (40 874), i.e. same-leaf contention was never the
    // limit. Distinct parts still publish in parallel.
    //
    // The keys are ordered by value before locking, so two publishers that share several parts cannot
    // deadlock by taking them in different orders. MATERIALIZED is load-bearing: without it the planner
    // is free to evaluate the lock call before the sort and reintroduce that deadlock.
    public readonly string SqlLockPublishParts =
$"""
WITH keys AS MATERIALIZED (
  SELECT unnest({SqlParam.LockKeys}) AS k ORDER BY 1
)
SELECT pg_advisory_xact_lock({SqlParam.LockNamespace}, k) FROM keys
;
""";


    // Publication serializes commits only inside (tenant, part). A visible sequence in a
    // different part must never advance the boundary past an uncommitted local message.
    // Start just before the earliest qualifying sequence, or after the last visible local
    // sequence when none qualifies. Loading also filters by date because clocks can skew.
    public readonly string SqlResolveDateFloor =
$"""
SELECT COALESCE(
  (SELECT MIN({settings.Message.Fields.MsgSeq}) - 1
   FROM {settings.GetQualifiedMsgTableName()}
   WHERE {settings.Message.Fields.TenantId}={SqlParam.TenantId}
     AND {settings.Message.Fields.MsgPart}={SqlParam.MsgPart}
     AND {settings.Message.Fields.MsgCreatedAt}>={SqlParam.FloorDate}),
  (SELECT MAX({settings.Message.Fields.MsgSeq})
   FROM {settings.GetQualifiedMsgTableName()}
   WHERE {settings.Message.Fields.TenantId}={SqlParam.TenantId}
     AND {settings.Message.Fields.MsgPart}={SqlParam.MsgPart}),
  0)
;
""";


    // C14-style idempotent schema upgrade, run from the add-post-sql hook on every migration pass.
    // A database created by an older version has no msg_seq at all; the columns are added in place
    // and stay no-ops on every later pass. Root tables only — the parent declaration propagates to
    // partitions created later automatically, and this library creates partitions itself, so no
    // per-partition ALTER is needed here.
    //
    // The msg/task upgrades make the *schema* of an existing deployment match the new binaries;
    // the offset upgrade adds the live BIGINT cursor next to the legacy UUID one (expand), so
    // the UUID column can keep serving old binaries during a rolling upgrade and is dropped by
    // a later contract version.
    //
    // Cursor translation is the one data step, and it runs from the same post-hook right after the
    // column is added: SqlTranslateLegacyCursors turns a pre-C2 UUID cursor into its msg_seq
    // boundary. It is guarded (`WHERE group_offset_seq = 0 AND group_offset <> empty`), so it does
    // work only while a group still has an untranslated legacy cursor — a schema-only pass on a
    // fresh or already-upgraded database matches no rows. Translation is conservative (no message
    // can be skipped; duplicates are possible when the historical msg_id order differs from the
    // DB-assigned msg_seq order), which is what an at-least-once consumer tolerates.
    //
    // ALTER ... BIGSERIAL fills msg_seq on pre-existing rows in physical order. That is enough for
    // the cursor; renumber those rows by msg_id (an optional one-off operator step) only if exact
    // historical ordering matters. Replay and retirement also need that same
    // sequence on each legacy task. Backfill once per task column, including upgrades that
    // already added the column with a zero default. Missing originals remain unproven.
    public readonly string SqlAddMsgSeqColumnToMsgTable =
$"""
ALTER TABLE {settings.GetQualifiedMsgTableName()}
ADD COLUMN IF NOT EXISTS {settings.Message.Fields.MsgSeq} BIGSERIAL NOT NULL
;
""";

    private static string BackfillTaskSequences(PgOutboxTableSettings settings)
    {
        var m = settings.Message.Fields;
        var t = settings.TaskQueue.Fields;
        string done = settings.DatabaseSchemaName.EscapeIdentifier() + ".__sa_task_seq_upgrades";
        return $"""
CREATE TABLE IF NOT EXISTS {done} (root oid, col smallint, PRIMARY KEY(root,col));
DO $task_upgrade$
BEGIN
  IF EXISTS (SELECT FROM pg_attribute WHERE attrelid=to_regclass('{QuoteLiteral(settings.GetQualifiedMsgTableName())}')
      AND attname=(parse_ident('{QuoteLiteral(m.MsgSeq)}'))[1] AND NOT attisdropped) THEN
    INSERT INTO {done}(root,col)
      SELECT attrelid,attnum FROM pg_attribute
      WHERE attrelid='{QuoteLiteral(settings.GetQualifiedTaskTableName())}'::regclass
        AND attname=(parse_ident('{QuoteLiteral(t.MsgSeq)}'))[1] AND NOT attisdropped
      ON CONFLICT DO NOTHING;
    IF FOUND THEN
      UPDATE {settings.GetQualifiedTaskTableName()} q SET {t.MsgSeq}=m.{m.MsgSeq}
      FROM {settings.GetQualifiedMsgTableName()} m
      WHERE q.{t.MsgSeq}=0 AND q.{t.TenantId}=m.{m.TenantId} AND q.{t.MsgPart}=m.{m.MsgPart}
        AND q.{t.MsgId}=m.{m.MsgId} AND q.{t.MsgCreatedAt}=m.{m.MsgCreatedAt}
        AND q.{t.MsgPayloadType}=m.{m.MsgPayloadType};
    END IF;
  END IF;
END
$task_upgrade$;
""";
    }

    public readonly string SqlAddMsgSeqColumnToTaskTable =
$"""
ALTER TABLE {settings.GetQualifiedTaskTableName()}
ADD COLUMN IF NOT EXISTS {settings.TaskQueue.Fields.MsgSeq} BIGINT NOT NULL DEFAULT 0;
{BackfillTaskSequences(settings)}
CREATE SEQUENCE IF NOT EXISTS {settings.DatabaseSchemaName.EscapeIdentifier()}.__sa_replay_id
    AS bigint INCREMENT BY -1 MINVALUE -4611686018427387903 MAXVALUE -1 START WITH -1 NO CYCLE;
""";

    public readonly string SqlAddGroupOffsetSeqColumnToOffsetTable =
$"""
ALTER TABLE {settings.GetQualifiedOffsetTableName()}
ADD COLUMN IF NOT EXISTS {settings.Offset.Fields.GroupOffsetSeq} BIGINT NOT NULL DEFAULT 0
;
""";


    // The cursor query (`SqlLoadConsumerGroup`) filters on (tenant_id, msg_part, msg_seq) and orders
    // by msg_seq, but the table's primary key is (msg_id, tenant_id, msg_part, msg_created_at) — its
    // leading column is the message id, so nothing in the key can serve that predicate. Without this
    // index the plan is a Seq Scan of *every daily leaf inside the window* plus a Sort of all matching
    // rows — including on a poll that finds the queue empty. LookbackInterval defaults to 7 days, so
    // that is seven leaves per poll per group per tenant: measured on 7 × 40k rows, 56.8 ms and
    // 10 377 shared buffers, against 0.166 ms and 14 buffers with this index.
    //
    // Only msg_seq is indexed, although the query also filters on tenant_id and msg_part. Those two
    // are the LIST partition keys: every row of a leaf already satisfies them by construction, so
    // inside the leaf their selectivity is zero and prefixing the key with them would only widen it.
    // Measured on the same 7 × 40k rows, (tenant_id, msg_part, msg_seq) cost 11 MB of index and 21
    // buffers per poll against 6.1 MB and 14 for (msg_seq) — same plan, smaller key.
    //
    // Declared on the ROOT: PostgreSQL propagates a partitioned table's index to every existing leaf
    // and to every partition created later, so no per-partition DDL is needed and future daily
    // partitions cannot silently miss it. `CONCURRENTLY` is not supported on a partitioned table, so
    // this is a regular (locking) DDL — it runs from the same add-post-sql hook, and on an existing
    // deployment that is what turns an unbounded table scan into an index range scan.
    //
    // Order matters in the hook: this must come *after* SqlAddMsgSeqColumnToMsgTable, because a
    // database upgraded from an older version gains msg_seq in that same pass. IF NOT EXISTS keeps
    // every later pass a no-op.
    public readonly string SqlCreateMsgCursorIndex =
$"""
CREATE INDEX IF NOT EXISTS {$"ix_{settings.Message.TableName}_cursor".QuoteDerivedIdentifier()}
ON {settings.GetQualifiedMsgTableName()} (
  {settings.Message.Fields.MsgSeq}
)
;
""";

    // Partial index for the rent query. Terminal task rows stay until retention drops their
    // partition, so an unindexed rent poll scans every finished row in the lookback window.
    // The predicate mirrors LockAndSelectStatusCodes; the key (task_id) matches ORDER BY
    // task_id LIMIT. The index therefore contains only rentable work, not the retained log.
    public readonly string SqlCreateTaskRentIndex =
$"""
CREATE INDEX IF NOT EXISTS {$"ix_{settings.TaskQueue.TableName}_rent".QuoteDerivedIdentifier()}
ON {settings.GetQualifiedTaskTableName()} (
  {settings.TaskQueue.Fields.TaskId}
)
WHERE {settings.TaskQueue.Fields.DeliveryStatusCode} IN ({LockAndSelectStatusCodes})
;
""";


    // Trace-id schema upgrade, run from the same add-post-sql hook as the msg_seq one. The column is
    // part of the CREATE TABLE definition for new deployments; an existing deployment gains it here.
    // Rows written before the upgrade keep the zero GUID, which is exactly the "no trace id" value —
    // a lookup by a generated id therefore never matches them.
    //
    // Deliberately NO index on msg_trace_id (see also Bulk/Readme: "Do not add indexes to __msg$").
    // GetByTraceIdAsync is bounded by tenant + day window, so it scans the pruned leaves exactly
    // like the unindexed payload-id lookups; a per-leaf index would cost WAL and write throughput on
    // every message to accelerate a tracking read that is rare by design.
    public readonly string SqlAddTraceIdColumnToMsgTable =
$"""
ALTER TABLE {settings.GetQualifiedMsgTableName()}
ADD COLUMN IF NOT EXISTS {settings.Message.Fields.MsgTraceId} UUID NOT NULL DEFAULT '{Guid.Empty}',
ADD COLUMN IF NOT EXISTS {settings.Message.Fields.MsgSpanId} BIGINT NOT NULL DEFAULT 0,
ADD COLUMN IF NOT EXISTS {settings.Message.Fields.MsgTraceFlags} SMALLINT NOT NULL DEFAULT 0
;
""";


    // ── Tracking (IPgOutboxMessageTracker) ──────────────────────────────────────────────────────
    // Read-only projections. The message table is LIST-partitioned by (tenant_id, msg_part) and by
    // day on msg_created_at; the task, delivery and error tables by (tenant_id, consumer_group) and
    // by day. Every template therefore requires a tenant and a window: without them the query would
    // scan every leaf the outbox owns.
    //
    // The task side is LEFT-JOINed on purpose: a message exists before any consumer group loads it,
    // and "no task row" is meaningful ("not loaded"), not an error. The projection is aliased
    // because msg_id/tenant_id/msg_part/msg_created_at are named the same in both tables — see
    // SqlTrackColumn. The reader depends on the projection ORDER, not on the aliases.
    public readonly string SqlTrackMessagesByPayload = BuildTrackMessages(
        settings,
        $"m.{settings.Message.Fields.MsgPayloadId}={SqlParam.PayloadId}",
        partFilter: null,
        joinTask: true);

    public readonly string SqlTrackMessagesByPayloadAndPart = BuildTrackMessages(
        settings,
        $"m.{settings.Message.Fields.MsgPayloadId}={SqlParam.PayloadId}",
        $"m.{settings.Message.Fields.MsgPart}={SqlParam.MsgPart}",
        joinTask: true);

    public readonly string SqlTrackMessageById = BuildTrackMessages(
        settings,
        $"m.{settings.Message.Fields.MsgId}={SqlParam.MsgId}",
        partFilter: null,
        joinTask: true);

    public readonly string SqlTrackMessagesByTraceId = BuildTrackMessages(
        settings,
        $"m.{settings.Message.Fields.MsgTraceId}={SqlParam.TraceId}",
        partFilter: null,
        joinTask: true);

    public readonly string SqlTrackMessagesByPayloads = BuildTrackMessages(
        settings,
        $"m.{settings.Message.Fields.MsgPayloadId}=ANY({SqlParam.PayloadIds})",
        partFilter: null,
        joinTask: true);

    public readonly string SqlTrackMessagesByPayloadsAndPart = BuildTrackMessages(
        settings,
        $"m.{settings.Message.Fields.MsgPayloadId}=ANY({SqlParam.PayloadIds})",
        $"m.{settings.Message.Fields.MsgPart}={SqlParam.MsgPart}",
        joinTask: true);

    // The task table is created lazily, on the first consumer-group load. Before that a message is
    // simply "not loaded", and the same projection has to be produced without the join.
    public readonly string SqlTrackMessagesByPayloadNoTask = BuildTrackMessages(
        settings,
        $"m.{settings.Message.Fields.MsgPayloadId}={SqlParam.PayloadId}",
        partFilter: null,
        joinTask: false);

    public readonly string SqlTrackMessagesByPayloadAndPartNoTask = BuildTrackMessages(
        settings,
        $"m.{settings.Message.Fields.MsgPayloadId}={SqlParam.PayloadId}",
        $"m.{settings.Message.Fields.MsgPart}={SqlParam.MsgPart}",
        joinTask: false);

    public readonly string SqlTrackMessageByIdNoTask = BuildTrackMessages(
        settings,
        $"m.{settings.Message.Fields.MsgId}={SqlParam.MsgId}",
        partFilter: null,
        joinTask: false);

    public readonly string SqlTrackMessagesByTraceIdNoTask = BuildTrackMessages(
        settings,
        $"m.{settings.Message.Fields.MsgTraceId}={SqlParam.TraceId}",
        partFilter: null,
        joinTask: false);

    public readonly string SqlTrackMessagesByPayloadsNoTask = BuildTrackMessages(
        settings,
        $"m.{settings.Message.Fields.MsgPayloadId}=ANY({SqlParam.PayloadIds})",
        partFilter: null,
        joinTask: false);

    public readonly string SqlTrackMessagesByPayloadsAndPartNoTask = BuildTrackMessages(
        settings,
        $"m.{settings.Message.Fields.MsgPayloadId}=ANY({SqlParam.PayloadIds})",
        $"m.{settings.Message.Fields.MsgPart}={SqlParam.MsgPart}",
        joinTask: false);


    // Newest-first + LIMIT, then reversed by the tracker: an ascending LIMIT would keep the OLDEST
    // attempts of a long-retrying message and hide the ones the caller is asking about.
    public readonly string SqlTrackHistory = $"""
SELECT
  l.{settings.Delivery.Fields.DeliveryId},
  l.{settings.Delivery.Fields.ConsumerGroup},
  l.{settings.Delivery.Fields.TaskId},
  l.{settings.Delivery.Fields.DeliveryStatusCode},
  l.{settings.Delivery.Fields.DeliveryStatusMessage},
  l.{settings.Delivery.Fields.DeliveryCreatedAt},
  l.{settings.Delivery.Fields.ErrorId}
FROM {settings.GetQualifiedDeliveryTableName()} l
WHERE
  l.{settings.Delivery.Fields.TenantId}={SqlParam.TenantId}
  AND l.{settings.Delivery.Fields.MsgPayloadId}={SqlParam.PayloadId}
  AND l.{settings.Delivery.Fields.DeliveryCreatedAt}>={SqlParam.WindowFrom}
  AND l.{settings.Delivery.Fields.DeliveryCreatedAt}<={SqlParam.WindowTo}
  AND ({SqlParam.ConsumerGroupId} IS NULL OR l.{settings.Delivery.Fields.ConsumerGroup}={SqlParam.ConsumerGroupId})
ORDER BY l.{settings.Delivery.Fields.DeliveryCreatedAt} DESC, l.{settings.Delivery.Fields.DeliveryId} DESC
LIMIT {SqlParam.Limit}
;
""";


    // Status counts for dashboards and health checks: one row per (group, status). Stuck is folded in
    // as a FILTER over the same pass — "Processing with an expired lease" is not a status of its own,
    // but it is the number an operator actually watches.
    public readonly string SqlTrackCounts = $"""
SELECT
  {settings.TaskQueue.Fields.ConsumerGroup},
  {settings.TaskQueue.Fields.DeliveryStatusCode},
  COUNT(*),
  COUNT(*) FILTER (
    WHERE {settings.TaskQueue.Fields.DeliveryStatusCode}={(int)DeliveryStatusCode.Processing}
      AND {settings.TaskQueue.Fields.TaskLockExpiresOn}<{SqlParam.NowDate}
  )
FROM {settings.GetQualifiedTaskTableName()}
WHERE
  {settings.TaskQueue.Fields.TenantId}={SqlParam.TenantId}
  AND {settings.TaskQueue.Fields.TaskCreatedAt}>={SqlParam.WindowFrom}
  AND {settings.TaskQueue.Fields.TaskCreatedAt}<={SqlParam.WindowTo}
  AND ({SqlParam.ConsumerGroupId} IS NULL OR {settings.TaskQueue.Fields.ConsumerGroup}={SqlParam.ConsumerGroupId})
  AND ({SqlParam.MsgPart} IS NULL OR {settings.TaskQueue.Fields.MsgPart}={SqlParam.MsgPart})
GROUP BY {settings.TaskQueue.Fields.ConsumerGroup}, {settings.TaskQueue.Fields.DeliveryStatusCode}
ORDER BY {settings.TaskQueue.Fields.ConsumerGroup}, {settings.TaskQueue.Fields.DeliveryStatusCode}
;
""";


    // Backlog measurement for the OpenTelemetry gauges: how many tasks one consumer group would rent
    // on its next poll, and the age of the oldest of them.
    //
    // The predicates mirror SqlLockAndSelect on purpose — same status set, same two-sided window,
    // same `task_lock_expires_on < now - BatchingWindow` — because anything else counts work the
    // delivery loop will not actually rent. Two mistakes are especially easy here and both produce a
    // backlog that never drains:
    //
    //   * dropping `msg_created_at >= @win_from` — tasks older than the group's lookback stay in the
    //     table until retention drops their partition, so they would be "ready" forever;
    //   * comparing the lease against `now` instead of `now - BatchingWindow` — a Warn task that is
    //     still waiting out its window is not rentable yet.
    //
    // The part and payload-type predicates of the rent query are deliberately absent: a group is
    // registered for one message type, and msg_part is denormalised here, so the group predicate
    // already bounds the row set. Terminal statuses (2xx, 301, 5xx, 508) are excluded — a dead letter
    // is not backlog.
    //
    // Tenants arrive as an array so one statement aggregates every tenant of the provider: the task
    // table is list-partitioned by (tenant_id, consumer_group), so ANY(...) still prunes leaves. The
    // result is one row per group; a group with nothing ready returns no row, which the caller reports
    // as a zero.
    public readonly string SqlTrackBacklog = $"""
SELECT
  t.{settings.TaskQueue.Fields.ConsumerGroup},
  COUNT(*),
  MIN(t.{settings.TaskQueue.Fields.MsgCreatedAt})
FROM {settings.GetQualifiedTaskTableName()} t
WHERE
  t.{settings.TaskQueue.Fields.TenantId}=ANY({SqlParam.TenantIds})
  AND t.{settings.TaskQueue.Fields.ConsumerGroup}={SqlParam.ConsumerGroupId}
  AND {RentalWindow(settings)}
  AND t.{settings.TaskQueue.Fields.MsgCreatedAt}>={SqlParam.BacklogFrom}
  AND t.{settings.TaskQueue.Fields.TaskCreatedAt}>={SqlParam.BacklogFrom}
  AND t.{settings.TaskQueue.Fields.MsgCreatedAt}<={SqlParam.RetryAfter}
  AND t.{settings.TaskQueue.Fields.DeliveryStatusCode} IN ({LockAndSelectStatusCodes})
  AND t.{settings.TaskQueue.Fields.TaskLockExpiresOn}<{SqlParam.RetryAfter}
GROUP BY t.{settings.TaskQueue.Fields.ConsumerGroup}
;
""";


    // Search over the task table alone: every column a dashboard needs (part, payload id, message
    // time) is denormalised there, so there is no join to the message table. The cursor is the
    // (msg_seq, task_id) pair — msg_seq is not unique in this table because a message has one task per
    // group. ORDER BY that pair is a sort over the window: the task table has no index on msg_seq
    // (its primary key starts at task_id), which is the accepted cost of not indexing the write path.
    public readonly string SqlTrackSearch = $"""
SELECT
  t.{settings.TaskQueue.Fields.TaskId},
  t.{settings.TaskQueue.Fields.ConsumerGroup},
  t.{settings.TaskQueue.Fields.MsgId},
  t.{settings.TaskQueue.Fields.MsgSeq},
  t.{settings.TaskQueue.Fields.MsgPayloadId},
  t.{settings.TaskQueue.Fields.MsgPart},
  t.{settings.TaskQueue.Fields.MsgCreatedAt},
  t.{settings.TaskQueue.Fields.TaskCreatedAt},
  t.{settings.TaskQueue.Fields.DeliveryStatusCode},
  t.{settings.TaskQueue.Fields.DeliveryStatusMessage},
  t.{settings.TaskQueue.Fields.DeliveryAttempt},
  t.{settings.TaskQueue.Fields.DeliveryCreatedAt},
  t.{settings.TaskQueue.Fields.TaskLockExpiresOn},
  t.{settings.TaskQueue.Fields.ErrorId}
FROM {settings.GetQualifiedTaskTableName()} t
WHERE
  t.{settings.TaskQueue.Fields.TenantId}={SqlParam.TenantId}
  AND t.{settings.TaskQueue.Fields.TaskCreatedAt}>={SqlParam.WindowFrom}
  AND t.{settings.TaskQueue.Fields.TaskCreatedAt}<={SqlParam.WindowTo}
  AND ({SqlParam.ConsumerGroupId} IS NULL OR t.{settings.TaskQueue.Fields.ConsumerGroup}={SqlParam.ConsumerGroupId})
  AND ({SqlParam.MsgPart} IS NULL OR t.{settings.TaskQueue.Fields.MsgPart}={SqlParam.MsgPart})
  AND ({SqlParam.Statuses} IS NULL OR t.{settings.TaskQueue.Fields.DeliveryStatusCode}=ANY({SqlParam.Statuses}))
  AND ({SqlParam.CursorSeq} IS NULL OR (t.{settings.TaskQueue.Fields.MsgSeq}, t.{settings.TaskQueue.Fields.TaskId}) > ({SqlParam.CursorSeq}, {SqlParam.CursorTask}))
ORDER BY t.{settings.TaskQueue.Fields.MsgSeq}, t.{settings.TaskQueue.Fields.TaskId}
LIMIT {SqlParam.Limit}
;
""";


    // The trace filter lives on the message table, so this variant joins it. The join keys are the
    // message identity denormalised onto the task (msg_id, tenant, part, created_at), i.e. the message
    // primary key, so the join does not become a scan by trace. Used only when
    // PgOutboxTaskQuery.TraceId is set; the no-trace path keeps the task-only query above.
    public readonly string SqlTrackSearchByTrace = $"""
SELECT
  t.{settings.TaskQueue.Fields.TaskId},
  t.{settings.TaskQueue.Fields.ConsumerGroup},
  t.{settings.TaskQueue.Fields.MsgId},
  t.{settings.TaskQueue.Fields.MsgSeq},
  t.{settings.TaskQueue.Fields.MsgPayloadId},
  t.{settings.TaskQueue.Fields.MsgPart},
  t.{settings.TaskQueue.Fields.MsgCreatedAt},
  t.{settings.TaskQueue.Fields.TaskCreatedAt},
  t.{settings.TaskQueue.Fields.DeliveryStatusCode},
  t.{settings.TaskQueue.Fields.DeliveryStatusMessage},
  t.{settings.TaskQueue.Fields.DeliveryAttempt},
  t.{settings.TaskQueue.Fields.DeliveryCreatedAt},
  t.{settings.TaskQueue.Fields.TaskLockExpiresOn},
  t.{settings.TaskQueue.Fields.ErrorId}
FROM {settings.GetQualifiedTaskTableName()} t
INNER JOIN {settings.GetQualifiedMsgTableName()} m
  ON m.{settings.Message.Fields.MsgId}=t.{settings.TaskQueue.Fields.MsgId}
 AND m.{settings.Message.Fields.TenantId}=t.{settings.TaskQueue.Fields.TenantId}
 AND m.{settings.Message.Fields.MsgPart}=t.{settings.TaskQueue.Fields.MsgPart}
 AND m.{settings.Message.Fields.MsgCreatedAt}=t.{settings.TaskQueue.Fields.MsgCreatedAt}
WHERE
  t.{settings.TaskQueue.Fields.TenantId}={SqlParam.TenantId}
  AND t.{settings.TaskQueue.Fields.TaskCreatedAt}>={SqlParam.WindowFrom}
  AND t.{settings.TaskQueue.Fields.TaskCreatedAt}<={SqlParam.WindowTo}
  AND m.{settings.Message.Fields.MsgTraceId}={SqlParam.TraceId}
  AND ({SqlParam.ConsumerGroupId} IS NULL OR t.{settings.TaskQueue.Fields.ConsumerGroup}={SqlParam.ConsumerGroupId})
  AND ({SqlParam.MsgPart} IS NULL OR t.{settings.TaskQueue.Fields.MsgPart}={SqlParam.MsgPart})
  AND ({SqlParam.Statuses} IS NULL OR t.{settings.TaskQueue.Fields.DeliveryStatusCode}=ANY({SqlParam.Statuses}))
  AND ({SqlParam.CursorSeq} IS NULL OR (t.{settings.TaskQueue.Fields.MsgSeq}, t.{settings.TaskQueue.Fields.TaskId}) > ({SqlParam.CursorSeq}, {SqlParam.CursorTask}))
ORDER BY t.{settings.TaskQueue.Fields.MsgSeq}, t.{settings.TaskQueue.Fields.TaskId}
LIMIT {SqlParam.Limit}
;
""";


    // Payload inspection for support: the bytes exactly as stored plus the type name from __type$.
    // The type table is small and unpartitioned, so the join is cheap; the no-type variant exists only
    // because the table is created lazily with the rest of the schema.
    public readonly string SqlTrackPayload = $"""
SELECT
  m.{settings.Message.Fields.MsgId},
  m.{settings.Message.Fields.MsgPayloadType},
  t.{settings.Type.Fields.TypeName},
  m.{settings.Message.Fields.MsgPayloadSize},
  m.{settings.Message.Fields.MsgPayload}
FROM {settings.GetQualifiedMsgTableName()} m
LEFT JOIN {settings.GetQualifiedTypeTableName()} t
  ON t.{settings.Type.Fields.TypeId}=m.{settings.Message.Fields.MsgPayloadType}
WHERE
  m.{settings.Message.Fields.TenantId}={SqlParam.TenantId}
  AND m.{settings.Message.Fields.MsgId}={SqlParam.MsgId}
  AND m.{settings.Message.Fields.MsgCreatedAt}>={SqlParam.WindowFrom}
  AND m.{settings.Message.Fields.MsgCreatedAt}<={SqlParam.WindowTo}
;
""";

    public readonly string SqlTrackPayloadNoType = $"""
SELECT
  m.{settings.Message.Fields.MsgId},
  m.{settings.Message.Fields.MsgPayloadType},
  NULL::text,
  m.{settings.Message.Fields.MsgPayloadSize},
  m.{settings.Message.Fields.MsgPayload}
FROM {settings.GetQualifiedMsgTableName()} m
WHERE
  m.{settings.Message.Fields.TenantId}={SqlParam.TenantId}
  AND m.{settings.Message.Fields.MsgId}={SqlParam.MsgId}
  AND m.{settings.Message.Fields.MsgCreatedAt}>={SqlParam.WindowFrom}
  AND m.{settings.Message.Fields.MsgCreatedAt}<={SqlParam.WindowTo}
;
""";


    // error_id is a hash of the composed exception text, so every row carrying the same id also
    // carries the same type and message. That lets the tracker look the rows up by id over the whole
    // window instead of pairing each task with one exact day: a consumer that reports a timestamp
    // with a non-zero offset makes StartOfDay land on a different instant than UTC midnight, and a
    // day-exact join would silently miss its error row.
    public readonly string SqlTrackErrors = $"""
SELECT
  {settings.Error.Fields.ErrorId},
  {settings.Error.Fields.ErrorType},
  {settings.Error.Fields.ErrorMessage}
FROM {settings.GetQualifiedErrorTableName()}
WHERE
  {settings.Error.Fields.ErrorId}=ANY({SqlParam.ErrorIds})
  AND {settings.Error.Fields.ErrorCreatedAt}>={SqlParam.WindowFrom}
  AND {settings.Error.Fields.ErrorCreatedAt}<={SqlParam.WindowTo}
ORDER BY {settings.Error.Fields.ErrorCreatedAt}
;
""";


    // The offset table is the storage's own group registry: a row appears on the group's first poll
    // (OutboxTaskLoader.InitializeOffsetAsync) and carries the cursor that group currently points at.
    // A group registered in DI but never started has no row — which is exactly the distinction a
    // caller needs between "this group has not consumed yet" and "there is no such group".
    public readonly string SqlTrackConsumerGroups = $"""
SELECT
  {settings.Offset.Fields.ConsumerGroup},
  {settings.Offset.Fields.TenantId},
  {settings.Offset.Fields.GroupOffsetSeq},
  {settings.Offset.Fields.GroupUpdatedAt}
FROM {settings.GetQualifiedOffsetTableName()}
WHERE {settings.Offset.Fields.TenantId}={SqlParam.TenantId}
ORDER BY {settings.Offset.Fields.ConsumerGroup}
;
""";


    // A broad retry addresses original tasks only. Continuing a chain requires the new task id.
    public readonly RequeueTemplate SqlRequeueByPayload = BuildRequeue(
        settings,
        $"{settings.TaskQueue.Fields.MsgPayloadId}={SqlParam.PayloadId} AND q.{settings.TaskQueue.Fields.TaskId}>0");

    public readonly RequeueTemplate SqlRequeueByMessageId = BuildRequeue(
        settings,
        $"{settings.TaskQueue.Fields.MsgId}={SqlParam.MsgId} AND q.{settings.TaskQueue.Fields.TaskId}>0");

    // The task id is what PgOutboxPoisonMessage hands the handler, and the task table's primary key
    // starts with it, so this is the cheapest requeue of all — no payload-id scan.
    public readonly RequeueTemplate SqlRequeueByTaskId = BuildRequeue(
        settings,
        $"{settings.TaskQueue.Fields.TaskId}={SqlParam.TaskId}");


    // The task, delivery and error tables are created lazily (on the first load / first error), so a
    // tracker call against a fresh deployment must not assume they exist. One pg_catalog lookup tells
    // the tracker which of the four tables it may query; names are bound as values, so quoting is a
    // non-issue here. `relkind` is filtered because pg_class also holds views, sequences, indexes and
    // toast tables: any of those sharing a name would be reported as a table that may be queried.
    public readonly string SqlTrackExistingTables = $"""
SELECT c.relname
FROM pg_class c
JOIN pg_namespace n ON n.oid = c.relnamespace
WHERE n.nspname={SqlParam.TrackSchema}
  AND c.relname=ANY({SqlParam.TrackTables})
  AND c.relkind IN ('r','p')
;
""";


    /// <summary>
    /// Escapes a value for a single-quoted SQL literal.
    /// </summary>
    /// <remarks>
    /// Used only by <see cref="SqlTranslateLegacyCursors"/>, the one place a configured name is
    /// embedded as text instead of as an identifier. Everywhere else a name goes through
    /// <c>EscapeIdentifier</c>, which quotes with double quotes and does not help inside a string
    /// literal. <c>ValidateName</c> rejects statement separators and line breaks but deliberately
    /// allows an apostrophe (a legal character in a PostgreSQL name), so it has to be doubled here.
    /// </remarks>
    private static string QuoteLiteral(string value) => value.Replace("'", "''", StringComparison.Ordinal);


    private static string BuildTrackMessages(
        PgOutboxTableSettings settings,
        string keyPredicate,
        string? partFilter,
        bool joinTask)
    {
        var msg = settings.Message.Fields;
        var task = settings.TaskQueue.Fields;

        string partLine = partFilter is null ? string.Empty : $"  AND {partFilter}\n";

        string taskColumns = joinTask
            ? $"""
  t.{task.ConsumerGroup} AS "{SqlTrackColumn.ConsumerGroup}",
  t.{task.TaskId} AS "{SqlTrackColumn.TaskId}",
  t.{task.DeliveryStatusCode} AS "{SqlTrackColumn.StatusCode}",
  t.{task.DeliveryStatusMessage} AS "{SqlTrackColumn.StatusMessage}",
  t.{task.DeliveryAttempt} AS "{SqlTrackColumn.Attempt}",
  t.{task.TaskCreatedAt} AS "{SqlTrackColumn.TaskCreatedAt}",
  t.{task.DeliveryCreatedAt} AS "{SqlTrackColumn.DeliveredAt}",
  t.{task.TaskLockExpiresOn} AS "{SqlTrackColumn.LockExpiresOn}",
  t.{task.ErrorId} AS "{SqlTrackColumn.ErrorId}"
"""
            // Typed NULLs keep the projection identical (and the reader ordinal-stable) when the task
            // table does not exist yet. Every one of these is NULL after the LEFT JOIN in the other
            // branch as well, so the reader never needs to know which branch produced the row.
            : $"""
  NULL::text AS "{SqlTrackColumn.ConsumerGroup}",
  NULL::bigint AS "{SqlTrackColumn.TaskId}",
  NULL::integer AS "{SqlTrackColumn.StatusCode}",
  NULL::text AS "{SqlTrackColumn.StatusMessage}",
  NULL::integer AS "{SqlTrackColumn.Attempt}",
  NULL::bigint AS "{SqlTrackColumn.TaskCreatedAt}",
  NULL::bigint AS "{SqlTrackColumn.DeliveredAt}",
  NULL::bigint AS "{SqlTrackColumn.LockExpiresOn}",
  NULL::bigint AS "{SqlTrackColumn.ErrorId}"
""";

        string from = joinTask
            ? $"""
FROM {settings.GetQualifiedMsgTableName()} m
LEFT JOIN {settings.GetQualifiedTaskTableName()} t
  ON t.{task.MsgId} = m.{msg.MsgId}
 AND t.{task.TenantId} = m.{msg.TenantId}
 AND t.{task.TaskCreatedAt}>={SqlParam.WindowFrom}
 AND t.{task.TaskCreatedAt}<={SqlParam.WindowTo}
"""
            : $"FROM {settings.GetQualifiedMsgTableName()} m";

        string orderBy = joinTask
            ? $"ORDER BY m.{msg.MsgSeq}, t.{task.ConsumerGroup}"
            : $"ORDER BY m.{msg.MsgSeq}";

        // One row too many: the tracker reads at most TrackingLimits.MaxRows rows and fails when it
        // sees more, so the LIMIT is what keeps the row set (and the fold over it) bounded while the
        // check stays loud instead of returning a truncated trace.
        string limit = $"LIMIT {TrackingLimits.MaxRows + 1}";

        return $"""
SELECT
  m.{msg.MsgId} AS "{SqlTrackColumn.MessageId}",
  m.{msg.MsgSeq} AS "{SqlTrackColumn.MsgSeq}",
  m.{msg.MsgPayloadId} AS "{SqlTrackColumn.PayloadId}",
  m.{msg.TenantId} AS "{SqlTrackColumn.TenantId}",
  m.{msg.MsgPart} AS "{SqlTrackColumn.Part}",
  m.{msg.MsgCreatedAt} AS "{SqlTrackColumn.CreatedAt}",
{taskColumns},
  m.{msg.MsgTraceId} AS "{SqlTrackColumn.TraceId}"
{from}
WHERE
  m.{msg.TenantId}={SqlParam.TenantId}
  AND m.{msg.MsgCreatedAt}>={SqlParam.WindowFrom}
  AND m.{msg.MsgCreatedAt}<={SqlParam.WindowTo}
  AND {keyPredicate}
{partLine}{orderBy}
{limit}
;
""";
    }


    private static string RentalWindow(PgOutboxTableSettings settings)
    {
        var t = settings.TaskQueue.Fields;
        return $"(t.{t.TaskId}<0 OR (t.{t.TaskCreatedAt}>={SqlParam.WindowFrom} AND t.{t.MsgCreatedAt}>={SqlParam.WindowFrom}))";
    }

    internal sealed record RequeueTemplate(string Groups, string Insert);

    private static RequeueTemplate BuildRequeue(PgOutboxTableSettings settings, string keyPredicate)
    {
        var task = settings.TaskQueue.Fields;
        var msg = settings.Message.Fields;

        var candidates = $"""
WITH eligible AS MATERIALIZED (
  SELECT q.*, EXISTS (
      SELECT FROM {settings.GetQualifiedMsgTableName()} m
      WHERE m.{msg.TenantId}=q.{task.TenantId} AND m.{msg.MsgPart}=q.{task.MsgPart}
        AND m.{msg.MsgId}=q.{task.MsgId} AND m.{msg.MsgSeq}=q.{task.MsgSeq}
        AND m.{msg.MsgCreatedAt}=q.{task.MsgCreatedAt}
        AND m.{msg.MsgPayloadType}=q.{task.MsgPayloadType}) AS available FROM {settings.GetQualifiedTaskTableName()} q
  WHERE q.{task.TenantId}={SqlParam.TenantId}
    AND q.{task.TaskCreatedAt}>={SqlParam.WindowFrom} AND q.{task.TaskCreatedAt}<={SqlParam.WindowTo}
    AND ({SqlParam.ConsumerGroupId} IS NULL OR q.{task.ConsumerGroup}={SqlParam.ConsumerGroupId})
    AND ({SqlParam.MsgPart} IS NULL OR q.{task.MsgPart}={SqlParam.MsgPart})
    AND q.{task.DeliveryStatusCode} IN (200,201,202,203,204,299,301,410,500,501,502,503,504,505,506,507,508)
    AND q.{keyPredicate}

)
""";
        return new(candidates + $" SELECT DISTINCT {task.ConsumerGroup} FROM eligible", $"""
SELECT pg_advisory_xact_lock_shared(hashtextextended('{QuoteLiteral(settings.GetQualifiedMsgTableName())}',{SqlParam.TenantId}::bigint));
{candidates}
, missing AS MATERIALIZED (
  SELECT DISTINCT {task.ConsumerGroup} FROM eligible
  WHERE available AND NOT ({task.ConsumerGroup}=ANY(@prepared))
), scheduled AS (
INSERT INTO {settings.GetQualifiedTaskTableName()} (
  {task.TenantId},{task.ConsumerGroup},{task.MsgPart},{task.MsgId},{task.MsgSeq},{task.MsgPayloadType},
  {task.MsgPayloadId},{task.MsgCreatedAt},{task.TaskCreatedAt},{task.TaskId})
SELECT q.{task.TenantId},q.{task.ConsumerGroup},q.{task.MsgPart},q.{task.MsgId},q.{task.MsgSeq},q.{task.MsgPayloadType},
  q.{task.MsgPayloadId},q.{task.MsgCreatedAt},{SqlParam.NowDate},nextval('{QuoteLiteral(settings.DatabaseSchemaName.EscapeIdentifier())}.__sa_replay_id')
FROM eligible q WHERE q.available AND NOT EXISTS (SELECT FROM missing)
RETURNING 1)
SELECT (SELECT count(*)::int FROM scheduled),
       count(*) FILTER(WHERE NOT available)::int,
       ARRAY(SELECT {task.ConsumerGroup} FROM missing) FROM eligible q;
""");
    }

    // Identifies the task-table partitions a load will need for future-dated messages. The loader
    // inserts such a task with task_created_at = msg_created_at, so its leaf must exist before the
    // INSERT reaches PostgreSQL. Only the first batch after the cursor matters: rows beyond LIMIT
    // are materialized on a later load, when the cursor has moved past this batch.
    public readonly string SqlSelectFutureLoadDays = $"""
WITH current_offset AS (
  SELECT COALESCE(
    (SELECT {settings.Offset.Fields.GroupOffsetSeq}
     FROM {settings.GetQualifiedOffsetTableName()}
     WHERE {settings.Offset.Fields.ConsumerGroup}={SqlParam.ConsumerGroupId}
       AND {settings.Offset.Fields.TenantId}={SqlParam.TenantId}),
    0) AS seq
)
SELECT DISTINCT (floor(m.{settings.Message.Fields.MsgCreatedAt}::numeric / 86400) * 86400)::bigint
FROM (
  SELECT msg.{settings.Message.Fields.MsgSeq}, msg.{settings.Message.Fields.MsgCreatedAt}
  FROM {settings.GetQualifiedMsgTableName()} AS msg CROSS JOIN current_offset
  WHERE
    msg.{settings.Message.Fields.MsgPart}={SqlParam.MsgPart}
    AND msg.{settings.Message.Fields.TenantId}={SqlParam.TenantId}
    AND msg.{settings.Message.Fields.MsgCreatedAt}>={SqlParam.WindowFrom}
    AND ({SqlParam.FloorDate} IS NULL OR msg.{settings.Message.Fields.MsgCreatedAt}>={SqlParam.FloorDate})
    AND msg.{settings.Message.Fields.MsgSeq}>current_offset.seq
    AND msg.{settings.Message.Fields.MsgPayloadType}={SqlParam.TypeId}
  ORDER BY msg.{settings.Message.Fields.MsgSeq}
  LIMIT {SqlParam.Limit}
) m
WHERE m.{settings.Message.Fields.MsgCreatedAt}>{SqlParam.NowDate}
ORDER BY 1
;
""";


    // NB: the cursor is `msg_seq`, the database-assigned insertion order, not `msg_id` (v7 UUID).
    // A v7 id is minted by application clocks, so a message inserted after the cursor advanced can
    // sort *below* it (skewed clocks between app instances, backdating) and would be skipped by
    // `msg_id > @offset` forever. `msg_seq` is assigned by the DB sequence at COPY time, so
    // "newer row" and "larger seq" are the same thing by construction. The ORDER BY seq + LIMIT
    // then walks a strict prefix of the message table, and the cursor (= max seq of the RETURNING
    // rows, which come from that same single data-modifying CTE) can never pass a not-yet-inserted
    // row. `task_created_at` is @now for an ordinary message; for a future-dated one it is the
    // message's availability instant, so the task stays inside the lookback window and its task
    // partition survives until rent time.
    public readonly string SqlLoadConsumerGroup = $"""
WITH inserted_rows AS(
  INSERT INTO {settings.GetQualifiedTaskTableName()}
    ({settings.TaskQueue.Fields.ConsumerGroup},
    {settings.TaskQueue.Fields.MsgId},
    {settings.TaskQueue.Fields.MsgSeq},
    {settings.TaskQueue.Fields.MsgPart},
    {settings.TaskQueue.Fields.TenantId},
    {settings.TaskQueue.Fields.MsgPayloadId},
    {settings.TaskQueue.Fields.MsgPayloadType},
    {settings.TaskQueue.Fields.MsgCreatedAt},
    {settings.TaskQueue.Fields.TaskCreatedAt})
  SELECT
    {SqlParam.ConsumerGroupId}
    ,{settings.Message.Fields.MsgId}
    ,{settings.Message.Fields.MsgSeq}
    ,{SqlParam.MsgPart}
    ,{SqlParam.TenantId}
    ,{settings.Message.Fields.MsgPayloadId}
    ,{settings.Message.Fields.MsgPayloadType}
    ,{settings.Message.Fields.MsgCreatedAt}
    ,GREATEST({SqlParam.NowDate}, {settings.Message.Fields.MsgCreatedAt})
  FROM {settings.GetQualifiedMsgTableName()}
  WHERE
    {settings.Message.Fields.MsgPart}={SqlParam.MsgPart}
    AND {settings.Message.Fields.TenantId}={SqlParam.TenantId}
    AND {settings.Message.Fields.MsgCreatedAt}>={SqlParam.WindowFrom}
    AND ({SqlParam.FloorDate} IS NULL OR {settings.Message.Fields.MsgCreatedAt}>={SqlParam.FloorDate})
    AND {settings.Message.Fields.MsgSeq}>{SqlParam.Offset}
    AND {settings.Message.Fields.MsgPayloadType}={SqlParam.TypeId}
  ORDER BY {settings.Message.Fields.MsgSeq}
  LIMIT {SqlParam.Limit}
  RETURNING {settings.TaskQueue.Fields.MsgSeq}
)
SELECT
  COUNT(*) AS copied_rows,
  (SELECT {settings.TaskQueue.Fields.MsgSeq} FROM inserted_rows
    ORDER BY {settings.TaskQueue.Fields.MsgSeq} DESC LIMIT 1) AS max_seq
FROM inserted_rows
;
""";


    // Terminal failure for a task that could not even be materialized (deserialization
    // exception in StartDeliveryCommand). Owned is the ownership gate: a stale worker matches no
    // row, so it creates neither an error nor a delivery-log record and cannot update the task.
    // Delivery-log and task update are one statement, mirroring SqlFinishDelivery, so a poison
    // task has the same attempt timeline as every other terminal outcome. The Default variant
    // also persists the optional __error$ row; Handled deliberately has no reference to that table.
    public readonly string SqlFailRentedTask = BuildFailRentedTask(settings, persistError: true);

    public readonly string SqlFailRentedTaskHandled = BuildFailRentedTask(settings, persistError: false);

    public readonly string SqlExpireTask = BuildFailRentedTask(settings, false, DeliveryStatusCode.MessageExpired);

    public readonly string SqlExpireMissing = BuildFailRentedTask(settings, false, DeliveryStatusCode.MessageExpired, true);

    private static string MissingPredicate(PgOutboxTableSettings settings)
    {
        var t = settings.TaskQueue.Fields;
        var m = settings.Message.Fields;
        return $"""
            t.{t.DeliveryStatusCode} IN ({LockAndSelectStatusCodes}) AND t.{t.TaskLockExpiresOn}<{SqlParam.CreatedAt}
            AND NOT EXISTS (SELECT FROM {settings.GetQualifiedMsgTableName()} m
                WHERE m.{m.TenantId}=t.{t.TenantId} AND m.{m.MsgPart}=t.{t.MsgPart}
                  AND m.{m.MsgId}=t.{t.MsgId} AND m.{m.MsgPayloadType}=t.{t.MsgPayloadType}
                  AND m.{m.MsgCreatedAt}=t.{t.MsgCreatedAt})
            ORDER BY t.{t.TaskId} LIMIT {SqlParam.Limit} FOR UPDATE OF t SKIP LOCKED
            """;
    }

    private static string BuildFailRentedTask(PgOutboxTableSettings settings, bool persistError,
        DeliveryStatusCode status = DeliveryStatusCode.MaximumAttemptsError, bool sweep = false)
    {
        string errorCte = persistError
            ? $"""
error_row AS (
  INSERT INTO {settings.GetQualifiedErrorTableName()}
    ({settings.Error.Fields.ErrorId},{settings.Error.Fields.ErrorType},{settings.Error.Fields.ErrorMessage},{settings.Error.Fields.ErrorCreatedAt})
  SELECT {SqlParam.ErrorId},{SqlParam.TypeName},{SqlParam.StatusMessage},{SqlParam.ErrorCreatedAt}
  FROM owned
  ON CONFLICT DO NOTHING
),
"""
            : string.Empty;

        string predicate = sweep ? MissingPredicate(settings) : $"""
    t.{settings.TaskQueue.Fields.TaskId}={SqlParam.TaskId}
    AND t.{settings.TaskQueue.Fields.TaskTransactId}={SqlParam.TransactId}
    AND t.{settings.TaskQueue.Fields.DeliveryStatusCode}={(int)DeliveryStatusCode.Processing}
  FOR UPDATE
""";
        string ownership = sweep ? $"t.{settings.TaskQueue.Fields.TaskCreatedAt}=inserted.{settings.Delivery.Fields.TaskCreatedAt}"
            : $"t.{settings.TaskQueue.Fields.TaskTransactId}={SqlParam.TransactId}";
        string errorId = persistError ? SqlParam.ErrorId : "0";

        return $"""
WITH owned AS (
  SELECT
    t.{settings.TaskQueue.Fields.TaskId},
    t.{settings.TaskQueue.Fields.TenantId},
    t.{settings.TaskQueue.Fields.ConsumerGroup},
    t.{settings.TaskQueue.Fields.MsgPayloadId},
    t.{settings.TaskQueue.Fields.TaskCreatedAt}
  FROM {settings.GetQualifiedTaskTableName()} t
  WHERE
    t.{settings.TaskQueue.Fields.TenantId}={SqlParam.TenantId}
    AND t.{settings.TaskQueue.Fields.ConsumerGroup}={SqlParam.ConsumerGroupId}
    AND {predicate}
),
{errorCte}inserted AS (
  INSERT INTO {settings.GetQualifiedDeliveryTableName()} (
    {settings.Delivery.Fields.DeliveryStatusCode}
    ,{settings.Delivery.Fields.DeliveryStatusMessage}
    ,{settings.Delivery.Fields.DeliveryCreatedAt}
    ,{settings.Delivery.Fields.MsgPayloadId}
    ,{settings.Delivery.Fields.TenantId}
    ,{settings.Delivery.Fields.ConsumerGroup}
    ,{settings.Delivery.Fields.TaskId}
    ,{settings.Delivery.Fields.TaskTransactId}
    ,{settings.Delivery.Fields.TaskLockExpiresOn}
    ,{settings.Delivery.Fields.TaskCreatedAt}
    ,{settings.Delivery.Fields.ErrorId}
  )
  SELECT
    {(int)status}
    ,{SqlParam.StatusMessage}
    ,{SqlParam.CreatedAt}
    ,owned.{settings.TaskQueue.Fields.MsgPayloadId}
    ,owned.{settings.TaskQueue.Fields.TenantId}
    ,owned.{settings.TaskQueue.Fields.ConsumerGroup}
    ,owned.{settings.TaskQueue.Fields.TaskId}
    ,{SqlParam.TransactId}
    ,0
    ,owned.{settings.TaskQueue.Fields.TaskCreatedAt}
    ,{errorId}
  FROM owned
  RETURNING *
)
UPDATE {settings.GetQualifiedTaskTableName()} t
SET
  {settings.TaskQueue.Fields.DeliveryId}=inserted.{settings.Delivery.Fields.DeliveryId}
  ,{settings.TaskQueue.Fields.DeliveryAttempt}=t.{settings.TaskQueue.Fields.DeliveryAttempt}+1
  ,{settings.TaskQueue.Fields.ErrorId}=inserted.{settings.Delivery.Fields.ErrorId}
  ,{settings.TaskQueue.Fields.DeliveryStatusCode}=inserted.{settings.Delivery.Fields.DeliveryStatusCode}
  ,{settings.TaskQueue.Fields.DeliveryStatusMessage}=inserted.{settings.Delivery.Fields.DeliveryStatusMessage}
  ,{settings.TaskQueue.Fields.DeliveryCreatedAt}=inserted.{settings.Delivery.Fields.DeliveryCreatedAt}
  ,{settings.TaskQueue.Fields.TaskLockExpiresOn}=inserted.{settings.Delivery.Fields.TaskLockExpiresOn}
FROM inserted
WHERE
  t.{settings.TaskQueue.Fields.TenantId}={SqlParam.TenantId}
  AND t.{settings.TaskQueue.Fields.ConsumerGroup}={SqlParam.ConsumerGroupId}
  AND t.{settings.TaskQueue.Fields.TaskId}=inserted.{settings.Delivery.Fields.TaskId}
  AND {ownership}
;
""";
    }

    public string SqlError(int count) => SqlError(settings, count);

    // NB: this `ON CONFLICT DO NOTHING` is load-bearing, unlike the one in SqlFinishDelivery.
    // The log table's primary key is (delivery_id, ...) with `delivery_id` BIGSERIAL, so a
    // conflict cannot occur and the clause there is dead weight. Here the primary key is
    // (error_id, error_created_at) where `error_id` is a hash of the error text and
    // `error_created_at` is truncated to the start of the day — so the *same* failure
    // reported in *two* batches on the same day collides, and this clause is what keeps
    // `__error$` from growing one row per batch. ErrorDeliveryCommand.GroupByException
    // relies on that dedup. Do not "clean this up" by symmetry with SqlFinishDelivery.
    private static string SqlError(PgOutboxTableSettings settings, int count) =>
$"""
INSERT INTO {settings.GetQualifiedErrorTableName()}
  ({settings.Error.Fields.ErrorId},{settings.Error.Fields.ErrorType},{settings.Error.Fields.ErrorMessage},{settings.Error.Fields.ErrorCreatedAt})
VALUES
{BuildErrorInsertValues(count)}
ON CONFLICT DO NOTHING
;
""";

    private static string BuildErrorInsertValues(int count)
    {
        // ~40–48 bytes per VALUES row (four indexed param names + separators). The estimate is a
        // floor — StringBuilder grows amortized if names run longer. No pool: these builders run
        // at most a handful of times per process (the SQL cache memoizes by chunk length), so an
        // ObjectPool<StringBuilder> here was pure overhead (M1).
        var sb = new StringBuilder(count * 48);
        for (int i = 0; i < count; i++)
        {
            if (i > 0) sb.Append(",\n");

            sb.Append('(')
              .Append(SqlParam.ErrorId).Append(i)
              .Append(',')
              .Append(SqlParam.TypeName).Append(i)
              .Append(',')
              .Append(SqlParam.StatusMessage).Append(i)
              .Append(',')
              .Append(SqlParam.CreatedAt).Append(i)
              .Append(')');
        }

        return sb.ToString();
    }


    // NB: the `delivery_attempt` CASE below deliberately exempts `Postpone` (103) from the attempt
    // counter. Deferral is fully consumer-governed: the consumer decides when — and whether — to give
    // up, so `MaxDeliveryAttempts` applies to failures (Warn), not to postponements. A consumer that
    // postpones indefinitely owns the dead-lettering decision itself: it must eventually call
    // Error/Error5xx (terminal) or start failing, at which point MaxDeliveryAttempts takes over.
    // This is a design decision, not an oversight — do not "fix" it by incrementing for 103 as well.
    public string SqlFinishDelivery(int count) => SqlFinishDelivery(settings, count);


    private static string SqlFinishDelivery(PgOutboxTableSettings settings, int count)
    {
        return
$"""
WITH inserted AS (
  INSERT INTO {settings.GetQualifiedDeliveryTableName()} (
    {settings.Delivery.Fields.DeliveryStatusCode}
    ,{settings.Delivery.Fields.DeliveryStatusMessage}
    ,{settings.Delivery.Fields.DeliveryCreatedAt}
    ,{settings.Delivery.Fields.MsgPayloadId}
    ,{settings.Delivery.Fields.TenantId}
    ,{settings.Delivery.Fields.ConsumerGroup}
    ,{settings.Delivery.Fields.TaskId}
    ,{settings.Delivery.Fields.TaskTransactId}
    ,{settings.Delivery.Fields.TaskLockExpiresOn}
    ,{settings.Delivery.Fields.TaskCreatedAt}
    ,{settings.Delivery.Fields.ErrorId}
  )
  VALUES
{BuildDeliveryInsertValues(count)}
  -- No ON CONFLICT clause here on purpose. The primary key of the log table is
  -- (delivery_id, ...) and `delivery_id` is BIGSERIAL, so a conflict is not merely unlikely,
  -- it is impossible. A real idempotency guarantee (same logical delivery retried) would need
  -- a separate UNIQUE key derived from the delivery identity; that is stage-3 work, not this.
  -- Do not copy the `ON CONFLICT DO NOTHING` from SqlError / SqlInsertType onto this insert:
  -- over there the conflict is genuine, over here the clause could only ever hide a bug.
  RETURNING *
)
UPDATE {settings.GetQualifiedTaskTableName()} task
SET
  {settings.TaskQueue.Fields.DeliveryId}=inserted.{settings.Delivery.Fields.DeliveryId}
  , {settings.TaskQueue.Fields.DeliveryAttempt}=task.{settings.TaskQueue.Fields.DeliveryAttempt}
    + CASE WHEN {(int)DeliveryStatusCode.Postpone}<>inserted.{settings.Delivery.Fields.DeliveryStatusCode}
        THEN 1
        ELSE 0
      END
  , {settings.TaskQueue.Fields.ErrorId}=inserted.{settings.Delivery.Fields.ErrorId}
  , {settings.TaskQueue.Fields.DeliveryStatusCode}=inserted.{settings.Delivery.Fields.DeliveryStatusCode}
  , {settings.TaskQueue.Fields.DeliveryStatusMessage}=inserted.{settings.Delivery.Fields.DeliveryStatusMessage}
  , {settings.TaskQueue.Fields.DeliveryCreatedAt}=inserted.{settings.Delivery.Fields.DeliveryCreatedAt}
  , {settings.TaskQueue.Fields.TaskLockExpiresOn}=inserted.{settings.Delivery.Fields.TaskLockExpiresOn}
FROM
  inserted
WHERE
  task.{settings.TaskQueue.Fields.TenantId}={SqlParam.TenantId}
  AND task.{settings.TaskQueue.Fields.ConsumerGroup}={SqlParam.ConsumerGroupId}
  AND task.{settings.TaskQueue.Fields.TaskId}=inserted.{settings.Delivery.Fields.TaskId}
  AND (task.{settings.TaskQueue.Fields.TaskCreatedAt}>={SqlParam.FromDate} OR task.{settings.TaskQueue.Fields.TaskId}<0)
  AND task.{settings.TaskQueue.Fields.TaskTransactId}={SqlParam.TransactId}
  AND task.{settings.TaskQueue.Fields.DeliveryStatusCode}={(int)DeliveryStatusCode.Processing}
;
""";
    }

    private static string BuildDeliveryInsertValues(int count)
    {
        // ~90–96 bytes per row: 8 indexed param names + the 3 common names (@tnt/@gr/@trn) repeated
        // in every VALUES row. Floor, not exact — see BuildErrorInsertValues. No pool (M1).
        var sb = new StringBuilder(count * 96);
        for (int i = 0; i < count; i++)
        {
            if (i > 0) sb.Append(",\n");

            sb.Append('(')
              .Append(SqlParam.StatusCode).Append(i).Append(',')
              .Append(SqlParam.StatusMessage).Append(i).Append(',')
              .Append(SqlParam.CreatedAt).Append(i).Append(',')
              .Append(SqlParam.PayloadId).Append(i).Append(',')
              .Append(SqlParam.TenantId).Append(',')
              .Append(SqlParam.ConsumerGroupId).Append(',')
              .Append(SqlParam.TaskId).Append(i).Append(',')
              .Append(SqlParam.TransactId).Append(',')
              .Append(SqlParam.LockExpiresOn).Append(i).Append(',')
              .Append(SqlParam.TaskCreatedAt).Append(i).Append(',')
              .Append(SqlParam.ErrorId).Append(i)
              .Append(')');
        }

        return sb.ToString();
    }
}

