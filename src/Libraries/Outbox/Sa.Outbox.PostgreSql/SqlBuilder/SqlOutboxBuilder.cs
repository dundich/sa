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
    PgOutboxTableSettings settings,
    int maxCachedRetryIds = PgOutboxConsumeSettings.DefaultMaxCachedRetryIds)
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



    // NB: the WHERE of `locked_tasks` must stay in sync with the WHERE of the final
    // SELECT ... JOIN. If a row is locked + flipped to Processing here but filtered out
    // there, the task is stranded in Processing with no delivery record and no payload
    // handed to the consumer. `msg_created_at` is denormalized in the task table, so the
    // message-side predicate can be mirrored here.
    //
    // StartDeliveryCommand binds $1 tenant, $2 group, $3 part, $4 type, $5 lookback,
    // $6 retry cutoff, $7 limit, $8 transaction, $9 lease expiry. The retry cutoff is
    // now - BatchingWindow, so an un-backoffed Warn still waits out the window.
    // $10 bounds the tail. $11, when present, covers every unfinished ID below $10.
    public readonly string SqlLockAndSelect = BuildRent(settings, withRetries: false);
    public readonly string SqlLockAndSelectWithRetries = BuildRent(settings, withRetries: true);

    // Both the read-only idle check and the locking rent use the same $1..$6 filters.
    private static string RentableTasks(PgOutboxTableSettings settings, string predicate) => $"""
  FROM {settings.GetQualifiedTaskTableName()} t
  WHERE
    t.{settings.TaskQueue.Fields.TenantId} = $1
    AND t.{settings.TaskQueue.Fields.ConsumerGroup} = $2
    AND {predicate}
    AND {RentalWindow(settings, "$5")}
    AND t.{settings.TaskQueue.Fields.MsgCreatedAt} <= $6
    AND t.{settings.TaskQueue.Fields.DeliveryStatusCode} IN (
      {LockAndSelectStatusCodes}
    )
    AND t.{settings.TaskQueue.Fields.TaskLockExpiresOn} < $6
    AND t.{settings.TaskQueue.Fields.MsgPart} = $3
    AND t.{settings.TaskQueue.Fields.MsgPayloadType}=$4
""";

    private static string RentCandidates(PgOutboxTableSettings settings, string predicate, string limit) => $"""
  SELECT
    t.{settings.TaskQueue.Fields.TaskId},
    t.{settings.TaskQueue.Fields.TenantId},
    t.{settings.TaskQueue.Fields.ConsumerGroup},
    t.{settings.TaskQueue.Fields.TaskCreatedAt}
{RentableTasks(settings, predicate)}
  ORDER BY t.{settings.TaskQueue.Fields.TaskId} ASC
  LIMIT {limit}
  FOR UPDATE SKIP LOCKED
""";

    private static string BuildRent(PgOutboxTableSettings settings, bool withRetries)
    {
        string id = $"t.{settings.TaskQueue.Fields.TaskId}";
        string tail = RentCandidates(settings, $"{id} >= $10",
            withRetries ? "($7 - (SELECT count(*) FROM older))" : "$7");
        // Separate index ranges even on a generic plan. Only lock the remaining quota
        // in the tail so no row outside the returned batch is reserved.
        string candidates = withRetries ? $"""
older AS MATERIALIZED (
{RentCandidates(settings, $"{id} < $10 AND {id} = ANY($11)", "$7")}
),
tail AS (
{tail}
),
locked_tasks AS (
  SELECT * FROM older
  UNION ALL
  SELECT * FROM tail
)
""" : $"""
locked_tasks AS (
{tail}
)
""";
        return $"""
WITH {candidates},
updated_tasks AS (
  UPDATE {settings.GetQualifiedTaskTableName()} t
  SET
    {settings.TaskQueue.Fields.DeliveryStatusCode} = {(int)DeliveryStatusCode.Processing},
    {settings.TaskQueue.Fields.TaskTransactId} = $8,
    {settings.TaskQueue.Fields.TaskLockExpiresOn} = $9
  FROM locked_tasks nt
  WHERE
    t.{settings.TaskQueue.Fields.TaskId} = nt.{settings.TaskQueue.Fields.TaskId}
    AND t.{settings.TaskQueue.Fields.TaskCreatedAt} = nt.{settings.TaskQueue.Fields.TaskCreatedAt}
    AND t.{settings.TaskQueue.Fields.TenantId} = nt.{settings.TaskQueue.Fields.TenantId}
    AND t.{settings.TaskQueue.Fields.ConsumerGroup} = nt.{settings.TaskQueue.Fields.ConsumerGroup}
  RETURNING
    t.{settings.TaskQueue.Fields.TaskId},
    t.{settings.TaskQueue.Fields.MsgSeq},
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
  m.{settings.Message.Fields.MsgSeq} IS NULL AS missing_original,
  m.{settings.Message.Fields.MsgPayload},
  m.{settings.Message.Fields.MsgTraceId},
  m.{settings.Message.Fields.MsgSpanId},
  m.{settings.Message.Fields.MsgTraceFlags}
FROM updated_tasks ut
LEFT JOIN {settings.GetQualifiedMsgTableName()} m
  ON ut.{settings.TaskQueue.Fields.MsgSeq} = m.{settings.Message.Fields.MsgSeq}
  AND m.{settings.Message.Fields.TenantId} = $1
  AND m.{settings.Message.Fields.MsgPart} = $3
  AND m.{settings.Message.Fields.MsgCreatedAt}=ut.{settings.TaskQueue.Fields.MsgCreatedAt}
  AND m.{settings.Message.Fields.MsgPayloadType}=$4

ORDER BY ut.{settings.TaskQueue.Fields.TaskId} ASC
""";
    }

    // NB: no `task_lock_expires_on > now` guard here, deliberately — ownership of a rented batch
    // is `task_transact_id` (+ status Processing), not the clock. The old guard was a false
    // negative generator: the column stores unix *seconds*, so any LockDuration below a second
    // truncates to "now" and the UPDATE matched nothing — every renewal of a sub-second lease
    // silently did nothing while the consumer kept working. With the guard gone, `0 rows` from
    // this statement means exactly one thing: the rows were re-rented by another worker (the
    // transact id was overwritten), which DeliveryTenant reports as a lost lock.
    public readonly string SqlExtendDelivery = BuildRenewal(settings, releasing: false);
    public readonly string SqlExtendDuringRelease = BuildRenewal(settings, releasing: true);

    private static string BuildRenewal(PgOutboxTableSettings settings, bool releasing)
    {
        var t = settings.TaskQueue.Fields;
        string table = settings.GetQualifiedTaskTableName();
        string owned = $"""
  {t.TenantId}={SqlParam.TenantId}
  AND {t.ConsumerGroup}={SqlParam.ConsumerGroupId}
  AND ({t.TaskCreatedAt}>={SqlParam.FromDate} OR {t.ParentTaskId} IS NOT NULL)
  AND {t.DeliveryStatusCode}={(int)DeliveryStatusCode.Processing}
  AND {t.TaskTransactId}={SqlParam.TransactId}
  AND {t.MsgPayloadType}={SqlParam.TypeId}
""";
        if (!releasing)
        {
            return $"""
UPDATE {table}
SET {t.TaskLockExpiresOn}={SqlParam.LockExpiresOn}
WHERE
{owned}
""";
        }

        // ACK and renewal can visit the same rows in opposite orders. Lock only available
        // rows before updating them. During consumption, skipping a busy row would instead
        // report a false lease loss, so only the release phase uses this statement.
        return $"""
WITH renewable AS MATERIALIZED (
  SELECT {t.TaskId}, {t.TaskCreatedAt}
  FROM {table}
  WHERE
{owned}
    AND {t.TaskId} = ANY({SqlParam.OwnedIds})
  FOR NO KEY UPDATE SKIP LOCKED
)
UPDATE {table} AS task
SET {t.TaskLockExpiresOn}={SqlParam.LockExpiresOn}
FROM renewable
WHERE task.{t.TenantId}={SqlParam.TenantId}
  AND task.{t.ConsumerGroup}={SqlParam.ConsumerGroupId}
  AND task.{t.TaskId}=renewable.{t.TaskId}
  AND task.{t.TaskCreatedAt}=renewable.{t.TaskCreatedAt}
""";
    }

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

    public readonly string SqlSelectTenantForMetrics = PgSampler.ReadPrefix + BuildSelectTenant(settings);
    public readonly string SqlSelectTenant = BuildSelectTenant(settings);

    // Every standard first-level LIST child covers one tenant. Probe the parent to respect
    // MVCC and row policies and to skip empty pre-created partitions. Fall back as a whole
    // for DEFAULT, unrecognized bounds, nonpartitioned tables or disabled runtime pruning.
    private static string BuildSelectTenant(PgOutboxTableSettings settings)
    {
        string table = settings.GetQualifiedMsgTableName();
        string tenant = settings.Message.Fields.TenantId;
        return $"""
            WITH bounds AS MATERIALIZED (
              SELECT substring(pg_get_expr(c.relpartbound, c.oid) FROM '^FOR VALUES IN [(]([0-9]+)[)]$') AS id
              FROM pg_catalog.pg_inherits i
              JOIN pg_catalog.pg_class c ON c.oid = i.inhrelid
              JOIN pg_catalog.pg_partitioned_table p ON p.partrelid = i.inhparent
              JOIN pg_catalog.pg_attribute a ON a.attrelid = p.partrelid AND a.attnum = p.partattrs[0]
              WHERE i.inhparent = '{QuoteLiteral(table)}'::regclass
                AND p.partstrat = 'l' AND a.attname = (parse_ident('{QuoteLiteral(tenant)}'))[1]
                AND a.atttypid = 'int4'::regtype AND current_setting('enable_partition_pruning') = 'on'
            ), strategy AS (
              SELECT coalesce(bool_and(id IS NOT NULL), false) AS probe FROM bounds
            )
            SELECT m.{tenant}
            FROM bounds b
            CROSS JOIN LATERAL (
              SELECT {tenant} FROM {table} WHERE {tenant} = b.id::int LIMIT 1
            ) m
            WHERE (SELECT probe FROM strategy)
            UNION ALL
            SELECT DISTINCT {tenant} FROM {table} WHERE NOT (SELECT probe FROM strategy)
            """;
    }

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


    private static string MessageSequence(PgOutboxTableSettings tables)
        => $"pg_get_serial_sequence('{QuoteLiteral(tables.GetQualifiedMsgTableName())}', (parse_ident('{QuoteLiteral(tables.Message.Fields.MsgSeq)}'))[1])::regclass";

    private static string ReplayLock(PgOutboxTableSettings tables)
        => $"hashtextextended('{QuoteLiteral(tables.GetQualifiedMsgTableName())}',{SqlParam.TenantId}::bigint)";

    // Recheck old exceptions regardless of their current nonterminal status: another
    // consumer may have rented a Retry and lost the lease. Only NEW exceptions must
    // be delayed retries. Never apply lookback, part or SKIP LOCKED to this probe.
    public readonly string SqlTaskFloor = BuildTaskFloor(settings, maxCachedRetryIds);

    private static string BuildTaskFloor(PgOutboxTableSettings settings, int maxCachedRetryIds)
    {
        var t = settings.TaskQueue.Fields;
        long probeLimit = (long)maxCachedRetryIds + 1;
        string pending = $"""
FROM {settings.GetQualifiedTaskTableName()}
WHERE {t.TenantId}=$1 AND {t.ConsumerGroup}=$2
  AND {t.DeliveryStatusCode} IN ({LockAndSelectStatusCodes})
""";
        // The extra row is always covered by the inclusive tail, even on overflow.
        // LEAST ignores NULL aggregates and caps an empty queue at the sampled high.
        return $"""
WITH pending AS MATERIALIZED (
  SELECT {t.TaskId} AS id, true AS keep
  {pending}
    AND {t.TaskId} < $3 AND {t.TaskId} = ANY($4)
  UNION ALL
  (SELECT {t.TaskId}, {t.DeliveryStatusCode} = {(int)DeliveryStatusCode.Retry} AND {t.TaskLockExpiresOn} >= $6
   {pending}
     AND {t.TaskId} >= $3
   ORDER BY {t.TaskId} ASC LIMIT {probeLimit})
  ORDER BY id ASC LIMIT {probeLimit}
), boundary AS (
  SELECT LEAST($5, min(id) FILTER (WHERE NOT keep),
               CASE WHEN count(*) = {probeLimit} THEN max(id) END) AS floor
  FROM pending
)
SELECT floor, (SELECT array_agg(id ORDER BY id) FROM pending WHERE id < floor)
FROM boundary
""";
    }

    private static string TaskSequenceFilter(PgOutboxTableSettings settings) => $"""
t.seqrelid = pg_get_serial_sequence('{QuoteLiteral(settings.GetQualifiedTaskTableName())}',
       (parse_ident('{QuoteLiteral(settings.TaskQueue.Fields.TaskId)}'))[1])::regclass
  AND t.seqcache = 1 AND t.seqincrement > 0 AND t.seqmin > 0 AND NOT t.seqcycle
  AND has_sequence_privilege(t.seqrelid, 'USAGE, SELECT')
""";

    // A missing row invalidates the hint. Only a negative result can skip work.
    // The full loader still computes the safe publication cap and advances the offset.
    internal readonly string SqlCheckIdle = BuildCheckIdle(settings);

    private static string BuildCheckIdle(PgOutboxTableSettings settings)
    {
        var m = settings.Message.Fields;
        var o = settings.Offset.Fields;
        string id = $"t.{settings.TaskQueue.Fields.TaskId}";
        return $"""
SELECT EXISTS (
  SELECT FROM {settings.GetQualifiedMsgTableName()} m
  WHERE m.{m.TenantId} = $1 AND m.{m.MsgPart} = $3 AND m.{m.MsgPayloadType} = $4
    AND m.{m.MsgCreatedAt} >= $5 AND m.{m.MsgSeq} > o.{o.GroupOffsetSeq}
) OR EXISTS (
  SELECT
{RentableTasks(settings, $"{id} >= $7")}
) OR EXISTS (
  SELECT
{RentableTasks(settings, $"{id} < $7 AND {id} = ANY($8)")}
) AS has_work
FROM {settings.GetQualifiedOffsetTableName()} o CROSS JOIN pg_catalog.pg_sequence t
WHERE o.{o.TenantId} = $1 AND o.{o.ConsumerGroup} = $2
  AND {TaskSequenceFilter(settings)}
  AND pg_relation_filenode(t.seqrelid) = $9 AND o.{o.GroupOffsetSeq} = $10
  AND pg_sequence_last_value(t.seqrelid) = $7
""";
    }

    // Capture H before sampling locks. A publisher registering after the snapshot
    // cannot have allocated a number <= H. Read messages in a fresh READ COMMITTED
    // statement so publishers whose marks disappeared at commit are visible.
    public readonly string SqlLockOffset = $"""
SELECT pg_advisory_xact_lock({SqlParam.LockOffset});
SELECT COALESCE(pg_sequence_last_value(m.seqrelid), 0),
       COALESCE(pg_sequence_last_value(t.seqrelid), 0), pg_relation_filenode(t.seqrelid)
FROM pg_catalog.pg_sequence m
LEFT JOIN pg_catalog.pg_sequence t
  ON {TaskSequenceFilter(settings)}
WHERE m.seqrelid = {MessageSequence(settings)}
  AND m.seqcache = 1 AND m.seqincrement > 0 AND m.seqmin > 0 AND NOT m.seqcycle;
WITH held AS MATERIALIZED (
  SELECT pid, classid, objid, objsubid FROM pg_catalog.pg_locks
  WHERE locktype = 'advisory' AND mode = 'ShareLock' AND granted
    AND database = (SELECT oid FROM pg_catalog.pg_database WHERE datname = current_database())
)
SELECT min(h), EXISTS (
  SELECT FROM held WHERE objsubid = 1
    AND ((classid::bigint << 32) | objid::bigint) = {ReplayLock(settings)}
) FROM (
  SELECT pid, min(((classid::bigint & 2147483647) << 32) | objid::bigint)
    FILTER (WHERE objsubid = 1 AND classid::bigint >= 2147483648) AS h
  FROM held
  WHERE pid IS NOT NULL
  GROUP BY pid
  HAVING bool_or(objsubid = 2 AND classid = {Services.PgAdvisoryKeys.PublishPartNamespace}
                 AND objid = {SqlParam.PartKey}::int::oid)
) AS per_pid;
""";

    public readonly string SqlLockPublishPart =
        $"SELECT pg_advisory_xact_lock({Services.PgAdvisoryKeys.PublishPartNamespace}, {SqlParam.PartKey});";

    // pg_locks exposes the two-int part key as objsubid 2 and a bigint as 1.
    // Mark the sequence value before COPY with the sign bit. Equal marks can coexist.
    public readonly string SqlSharedPublish = $"""
SELECT pg_advisory_xact_lock_shared({Services.PgAdvisoryKeys.PublishPartNamespace}, {SqlParam.PartKey});
SELECT pg_advisory_xact_lock_shared('-9223372036854775808'::bigint |
  COALESCE(pg_sequence_last_value({MessageSequence(settings)}), 0));
""";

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


    // ── Tracking (IPgOutboxMessageTracker) ──────────────────────────────────────────────────────
    // Read-only projections. The message table is LIST-partitioned by (tenant_id, msg_part) and by
    // day on msg_created_at; the task, delivery and error tables by (tenant_id, consumer_group) and
    // by day. Every template therefore requires a tenant and a window: without them the query would
    // scan every leaf the outbox owns.
    //
    // The task side is LEFT-JOINed on purpose: a message exists before any consumer group loads it,
    // and "no task row" is meaningful ("not loaded"), not an error. The projection is aliased
    // because msg_seq/tenant_id/msg_part/msg_created_at are named the same in both tables — see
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

    public readonly string SqlTrackMessageBySequence = BuildTrackMessages(
        settings,
        $"m.{settings.Message.Fields.MsgSeq}={SqlParam.MsgSeq}",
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

    public readonly string SqlTrackMessageBySequenceNoTask = BuildTrackMessages(
        settings,
        $"m.{settings.Message.Fields.MsgSeq}={SqlParam.MsgSeq}",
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
    public readonly string SqlTrackBacklog = BuildBacklog(settings, settings.TaskQueue.Fields.ConsumerGroup);
    public readonly string SqlTrackBacklogByTenant = BuildBacklog(settings, settings.TaskQueue.Fields.TenantId);

    public readonly string SqlRoutedBacklog = BuildBacklog(settings, settings.TaskQueue.Fields.ConsumerGroup, true);
    public readonly string SqlRoutedBacklogByTenant = BuildBacklog(settings, settings.TaskQueue.Fields.TenantId, true);

    private static string BuildBacklog(PgOutboxTableSettings settings, string dimension, bool routed = false)
    {
        var t = settings.TaskQueue.Fields;
        var ty = settings.Type.Fields;
        string route = routed ? $"""
          AND EXISTS (
            SELECT FROM unnest(@parts, @types) AS r(part, name)
            JOIN {settings.GetQualifiedTypeTableName()} ty ON ty.{ty.TypeName} = r.name
            WHERE t.{t.MsgPart} = r.part AND t.{t.MsgPayloadType} = ty.{ty.TypeId}
          )
        """ : "";
        return $"""
{PgSampler.ReadPrefix}
SELECT
  t.{dimension},
  COUNT(*),
  MIN(t.{settings.TaskQueue.Fields.MsgCreatedAt})
FROM {settings.GetQualifiedTaskTableName()} t
WHERE
  t.{settings.TaskQueue.Fields.TenantId}=ANY({SqlParam.TenantIds})
  AND t.{settings.TaskQueue.Fields.ConsumerGroup}={SqlParam.ConsumerGroupId}
{route}
  AND {RentalWindow(settings, SqlParam.WindowFrom)}
  AND t.{settings.TaskQueue.Fields.MsgCreatedAt}>={SqlParam.BacklogFrom}
  AND t.{settings.TaskQueue.Fields.TaskCreatedAt}>={SqlParam.BacklogFrom}
  AND t.{settings.TaskQueue.Fields.MsgCreatedAt}<={SqlParam.RetryAfter}
  AND t.{settings.TaskQueue.Fields.DeliveryStatusCode} IN ({LockAndSelectStatusCodes})
  AND t.{settings.TaskQueue.Fields.TaskLockExpiresOn}<{SqlParam.RetryAfter}
GROUP BY t.{dimension}
;
""";
    }


    // Search over the task table alone: every column a dashboard needs (part, payload id, message
    // time) is denormalised there, so there is no join to the message table. The cursor is the
    // (msg_seq, task_id) pair — msg_seq is not unique in this table because a message has one task per
    // group. ORDER BY that pair is a sort over the window: the task table has no index on msg_seq
    // (its primary key starts at task_id), which is the accepted cost of not indexing the write path.
    public readonly string SqlTrackSearch = $"""
SELECT
  t.{settings.TaskQueue.Fields.TaskId},
  t.{settings.TaskQueue.Fields.ConsumerGroup},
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
  t.{settings.TaskQueue.Fields.ErrorId},
  t.{settings.TaskQueue.Fields.ParentTaskId}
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
    // message identity denormalised onto the task (msg_seq, tenant, part, created_at), i.e. the message
    // primary key, so the join does not become a scan by trace. Used only when
    // PgOutboxTaskQuery.TraceId is set; the no-trace path keeps the task-only query above.
    public readonly string SqlTrackSearchByTrace = $"""
SELECT
  t.{settings.TaskQueue.Fields.TaskId},
  t.{settings.TaskQueue.Fields.ConsumerGroup},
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
  t.{settings.TaskQueue.Fields.ErrorId},
  t.{settings.TaskQueue.Fields.ParentTaskId}
FROM {settings.GetQualifiedTaskTableName()} t
INNER JOIN {settings.GetQualifiedMsgTableName()} m
  ON m.{settings.Message.Fields.MsgSeq}=t.{settings.TaskQueue.Fields.MsgSeq}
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
  m.{settings.Message.Fields.MsgSeq},
  m.{settings.Message.Fields.MsgPayloadType},
  t.{settings.Type.Fields.TypeName},
  m.{settings.Message.Fields.MsgPayloadSize},
  m.{settings.Message.Fields.MsgPayload}
FROM {settings.GetQualifiedMsgTableName()} m
LEFT JOIN {settings.GetQualifiedTypeTableName()} t
  ON t.{settings.Type.Fields.TypeId}=m.{settings.Message.Fields.MsgPayloadType}
WHERE
  m.{settings.Message.Fields.TenantId}={SqlParam.TenantId}
  AND m.{settings.Message.Fields.MsgSeq}={SqlParam.MsgSeq}
  AND m.{settings.Message.Fields.MsgCreatedAt}>={SqlParam.WindowFrom}
  AND m.{settings.Message.Fields.MsgCreatedAt}<={SqlParam.WindowTo}
;
""";

    public readonly string SqlTrackPayloadNoType = $"""
SELECT
  m.{settings.Message.Fields.MsgSeq},
  m.{settings.Message.Fields.MsgPayloadType},
  NULL::text,
  m.{settings.Message.Fields.MsgPayloadSize},
  m.{settings.Message.Fields.MsgPayload}
FROM {settings.GetQualifiedMsgTableName()} m
WHERE
  m.{settings.Message.Fields.TenantId}={SqlParam.TenantId}
  AND m.{settings.Message.Fields.MsgSeq}={SqlParam.MsgSeq}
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
        $"{settings.TaskQueue.Fields.MsgPayloadId}={SqlParam.PayloadId} AND q.{settings.TaskQueue.Fields.ParentTaskId} IS NULL");

    public readonly RequeueTemplate SqlRequeueBySequence = BuildRequeue(
        settings,
        $"{settings.TaskQueue.Fields.MsgSeq}={SqlParam.MsgSeq} AND q.{settings.TaskQueue.Fields.ParentTaskId} IS NULL");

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
  t.{task.ErrorId} AS "{SqlTrackColumn.ErrorId}",
  t.{task.ParentTaskId} AS "{SqlTrackColumn.ParentTaskId}"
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
  NULL::bigint AS "{SqlTrackColumn.ErrorId}",
  NULL::bigint AS "{SqlTrackColumn.ParentTaskId}"
""";

        string from = joinTask
            ? $"""
FROM {settings.GetQualifiedMsgTableName()} m
LEFT JOIN {settings.GetQualifiedTaskTableName()} t
  ON t.{task.MsgSeq} = m.{msg.MsgSeq}
 AND t.{task.TenantId} = m.{msg.TenantId}
 AND t.{task.MsgPart} = m.{msg.MsgPart}
 AND t.{task.MsgCreatedAt} = m.{msg.MsgCreatedAt}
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


    private static string RentalWindow(PgOutboxTableSettings settings, string windowFrom)
    {
        var t = settings.TaskQueue.Fields;
        return $"(t.{t.ParentTaskId} IS NOT NULL OR (t.{t.TaskCreatedAt}>={windowFrom} AND t.{t.MsgCreatedAt}>={windowFrom}))";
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
        AND m.{msg.MsgSeq}=q.{task.MsgSeq}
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
SELECT pg_advisory_xact_lock_shared({ReplayLock(settings)});
{candidates}
, missing AS MATERIALIZED (
  SELECT DISTINCT {task.ConsumerGroup} FROM eligible
  WHERE available AND NOT ({task.ConsumerGroup}=ANY(@prepared))
), scheduled AS (
INSERT INTO {settings.GetQualifiedTaskTableName()} (
  {task.TenantId},{task.ConsumerGroup},{task.MsgPart},{task.MsgSeq},{task.MsgPayloadType},
  {task.MsgPayloadId},{task.MsgCreatedAt},{task.TaskCreatedAt},{task.ParentTaskId})
SELECT q.{task.TenantId},q.{task.ConsumerGroup},q.{task.MsgPart},q.{task.MsgSeq},q.{task.MsgPayloadType},
  q.{task.MsgPayloadId},q.{task.MsgCreatedAt},{SqlParam.NowDate},q.{task.TaskId}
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


    // OutboxTaskLoader binds $1 tenant, $2 group, $3 part, $4 type, $5 lookback,
    // $6 current time, $7 limit, $8 offset, $9 safe sequence, $10 optional date floor.
    // The leading msg_seq in the primary key supports both cursor scans and message lookups.
    // `task_created_at` is $6 for an ordinary message; for a future-dated one it is the
    // message's availability instant, so the task stays inside the lookback window and its task
    // partition survives until rent time.
    public readonly string SqlLoadConsumerGroup = $"""
WITH inserted_rows AS(
  INSERT INTO {settings.GetQualifiedTaskTableName()}
    ({settings.TaskQueue.Fields.ConsumerGroup},
    {settings.TaskQueue.Fields.MsgSeq},
    {settings.TaskQueue.Fields.MsgPart},
    {settings.TaskQueue.Fields.TenantId},
    {settings.TaskQueue.Fields.MsgPayloadId},
    {settings.TaskQueue.Fields.MsgPayloadType},
    {settings.TaskQueue.Fields.MsgCreatedAt},
    {settings.TaskQueue.Fields.TaskCreatedAt})
  SELECT
    $2
    ,{settings.Message.Fields.MsgSeq}
    ,$3
    ,$1
    ,{settings.Message.Fields.MsgPayloadId}
    ,{settings.Message.Fields.MsgPayloadType}
    ,{settings.Message.Fields.MsgCreatedAt}
    ,GREATEST($6, {settings.Message.Fields.MsgCreatedAt})
  FROM {settings.GetQualifiedMsgTableName()}
  WHERE
    {settings.Message.Fields.MsgPart}=$3
    AND {settings.Message.Fields.TenantId}=$1
    AND {settings.Message.Fields.MsgCreatedAt}>=$5
    AND ($10 IS NULL OR {settings.Message.Fields.MsgCreatedAt}>=$10)
    AND {settings.Message.Fields.MsgSeq}>$8
    AND {settings.Message.Fields.MsgSeq}<=$9
    AND {settings.Message.Fields.MsgPayloadType}=$4
  ORDER BY {settings.Message.Fields.MsgSeq}
  LIMIT $7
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
                  AND m.{m.MsgSeq}=t.{t.MsgSeq} AND m.{m.MsgPayloadType}=t.{t.MsgPayloadType}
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

    // FinishDeliveryCommand binds $1..$8 in unnest column order, then $9 tenant,
    // $10 group, $11 lookback and $12 transaction.
    // Match the full task key so each inserted row can target its own daily partition.
    // A min/max range can make PostgreSQL rescan the entire CTE for every rented row.
    public readonly string SqlFinishDelivery =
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
  SELECT r.code, r.message, r.created, r.payload, $9, $10,
         r.task_id, $12, r.expires, r.task_created, r.error_id
  FROM unnest($1, $2, $3, $4,
              $5, $6, $7, $8)
    AS r(code, message, created, payload, task_id, expires, task_created, error_id)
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
  task.{settings.TaskQueue.Fields.TenantId}=$9
  AND task.{settings.TaskQueue.Fields.ConsumerGroup}=$10
  AND task.{settings.TaskQueue.Fields.TaskId}=inserted.{settings.Delivery.Fields.TaskId}
  AND task.{settings.TaskQueue.Fields.TaskCreatedAt}=inserted.{settings.Delivery.Fields.TaskCreatedAt}
  AND (task.{settings.TaskQueue.Fields.TaskCreatedAt}>=$11 OR task.{settings.TaskQueue.Fields.ParentTaskId} IS NOT NULL)
  AND task.{settings.TaskQueue.Fields.TaskTransactId}=$12
  AND task.{settings.TaskQueue.Fields.DeliveryStatusCode}={(int)DeliveryStatusCode.Processing}
;
""";
}
