using Sa.Outbox.Delivery;
using Sa.Outbox.PostgreSql.Configuration;
using Sa.Outbox.PostgreSql.SqlBuilder;
using System.Text;

namespace Sa.Outbox.PostgreSqlTests.Commands;

/// <summary>
/// Pins the shape of the generated SQL for the changes made in review stage 1.
/// </summary>
/// <remarks>
/// These are not tests of behaviour — the delivery suites cover that. They exist because every
/// one of the three properties asserted here is something a later reader would plausibly
/// "restore", each time for an apparently good reason:
///
/// <list type="bullet">
/// <item><c>SqlSelectTenant</c> would be rewritten back to a window function by anyone who wants
/// deterministic row order, reintroducing an O(messages) sort on the server.</item>
/// <item>The absence of <c>ON CONFLICT</c> in <c>SqlFinishDelivery</c> and its presence in
/// <c>SqlError</c> look like an inconsistency, and "symmetry" is a good-sounding reason to add
/// one back. The two differ on purpose: the log table's key is BIGSERIAL and cannot conflict,
/// the error table's key is a hash of the message and conflicts deliberately.</item>
/// <item>The <c>@to</c> placeholder is gone, replaced by three separately named parameters. A
/// future change that points <c>@rty_at</c> at <c>filter.NowDate</c> would look like a cleanup
/// and would quietly remove the batching-window delay before an un-backoffed retry.</item>
/// </list>
///
/// No database required.
/// </remarks>
public class SqlOutboxBuilderTests
{
    private static SqlOutboxBuilder Create()
        => new(new PgOutboxTableSettings());

    /// <summary>
    /// Strips SQL line comments. Both templates carry comments that name the very keywords
    /// these tests assert on, and the property under test is about executable SQL — otherwise
    /// documenting the absence of a clause would fail the test that checks for it.
    /// </summary>
    private static string ExecutableSql(string sql)
        => string.Join('\n', sql
            .Split('\n')
            .Select(line => line.Contains("--", StringComparison.Ordinal) ? line[..line.IndexOf("--", StringComparison.Ordinal)] : line));

    [Fact]
    public void SqlExtendDelivery_DoesNotGateRenewalOnTheExpiryClock()
    {
        // Ownership of a rented batch is `task_transact_id` (+ Processing), not the lock timestamp.
        // The removed `task_lock_expires_on > now` guard looked like a safety net but was a false
        // negative generator: the column keeps unix *seconds*, so a sub-second LockDuration
        // truncates to "now" and every renewal matched nothing — the lease quietly expired under a
        // consumer that believed it still owned the batch. With the guard gone, 0 rows means one
        // thing only: another worker re-rented the batch.
        var settings = new PgOutboxTableSettings();
        var sql = ExecutableSql(Create().SqlExtendDelivery);

        Assert.DoesNotContain(SqlParam.NowDate, sql, StringComparison.Ordinal);
        Assert.Contains(settings.TaskQueue.Fields.TaskTransactId, sql, StringComparison.Ordinal);
        Assert.Contains(SqlParam.TransactId, sql, StringComparison.Ordinal);
        Assert.Contains(
            $"{settings.TaskQueue.Fields.DeliveryStatusCode}={(int)DeliveryStatusCode.Processing}",
            sql,
            StringComparison.Ordinal);
    }

    [Fact]
    public void SqlSelectTenant_UsesDistinct_NotAWindowFunction()
    {
        var sql = ExecutableSql(Create().SqlSelectTenant);

        Assert.Contains("SELECT DISTINCT", sql, StringComparison.Ordinal);
        Assert.DoesNotContain("ROW_NUMBER", sql, StringComparison.Ordinal);
        Assert.DoesNotContain("OVER", sql, StringComparison.Ordinal);
        Assert.DoesNotContain("ranked", sql, StringComparison.Ordinal);
    }

    [Fact]
    public void SqlSelectTenant_ProjectsOnlyTheTenantColumn()
    {
        // SelectTenantCommand reads by column name, so DISTINCT must not rename or
        // hide the column — only the one column may come back.
        var settings = new PgOutboxTableSettings();
        var sql = Create().SqlSelectTenant;

        Assert.Contains(settings.Message.Fields.TenantId, sql, StringComparison.Ordinal);
        Assert.DoesNotContain("*", sql, StringComparison.Ordinal);
    }

    [Fact]
    public void SqlFinishDelivery_HasNoConflictClause()
    {
        // delivery_id is BIGSERIAL, so a primary-key conflict on the log table is impossible
        // and ON CONFLICT here could only ever swallow a bug.
        var sql = ExecutableSql(Create().SqlFinishDelivery(1));

        Assert.DoesNotContain("ON CONFLICT", sql, StringComparison.Ordinal);
        Assert.Contains("RETURNING", sql, StringComparison.Ordinal);
    }

    [Fact]
    public void SqlError_KeepsItsConflictClause()
    {
        // The counter-test to the one above, and the reason this file exists. error_id is a
        // hash of the error text and error_created_at is day-truncated, so the same failure in
        // two batches on one day collides — the clause is the dedup that ErrorDeliveryCommand
        // relies on.
        var sql = ExecutableSql(Create().SqlError(1));

        Assert.Contains("ON CONFLICT DO NOTHING", sql, StringComparison.Ordinal);
    }

    [Fact]
    public void SqlInsertType_KeepsItsConflictClause()
    {
        // type_id is a hash of the type name, same reasoning as SqlError.
        var sql = ExecutableSql(Create().SqlInsertType);

        Assert.Contains("ON CONFLICT DO NOTHING", sql, StringComparison.Ordinal);
    }

    [Fact]
    public void SqlLockAndSelect_UsesNamedWindowParameters()
    {
        var sql = Create().SqlLockAndSelect;

        Assert.Contains(SqlParam.WindowFrom, sql, StringComparison.Ordinal);
        Assert.Contains(SqlParam.RetryAfter, sql, StringComparison.Ordinal);
    }

    [Fact]
    public void SqlLoadConsumerGroup_UsesOnlyLookbackLowerBound()
    {
        // Upper time bound must NOT gate cursor advancement: a message with a lower msg_seq and
        // a future msg_created_at would otherwise be skipped forever once a newer eligible row
        // advances the cursor. Batching is enforced by SqlLockAndSelect instead.
        var load = ExecutableSql(Create().SqlLoadConsumerGroup);
        var rent = ExecutableSql(Create().SqlLockAndSelect);

        Assert.Contains(SqlParam.WindowFrom, load, StringComparison.Ordinal);
        Assert.DoesNotContain(SqlParam.WindowTo, load, StringComparison.Ordinal);
        Assert.Contains(SqlParam.RetryAfter, rent, StringComparison.Ordinal);
        Assert.Contains("msg_created_at<=" + SqlParam.RetryAfter, rent.Replace(" ", string.Empty), StringComparison.Ordinal);
    }

    [Fact]
    public void SqlLoadConsumerGroup_AnchorsFutureTaskToItsAvailabilityDay()
    {
        string load = ExecutableSql(Create().SqlLoadConsumerGroup).Replace(" ", string.Empty);
        string future = ExecutableSql(Create().SqlSelectFutureLoadDays).Replace(" ", string.Empty);

        Assert.Contains($"GREATEST({SqlParam.NowDate},msg_created_at)", load, StringComparison.Ordinal);
        Assert.Contains("current_offset", future, StringComparison.Ordinal);
        Assert.Contains($"msg_seq>current_offset.seq", future, StringComparison.Ordinal);
        Assert.Contains($"msg_created_at>{SqlParam.NowDate}", future, StringComparison.Ordinal);
        Assert.Contains("LIMIT" + SqlParam.Limit, future, StringComparison.Ordinal);
        Assert.True(future.IndexOf("LIMIT", StringComparison.Ordinal)
            < future.IndexOf($"msg_created_at>{SqlParam.NowDate}", StringComparison.Ordinal));
    }

    [Fact]
    public void FailRentedTask_DefaultAndHandled_DifferOnlyInErrorTableAccess()
    {
        var settings = new PgOutboxTableSettings();
        var builder = Create();
        string defaultSql = ExecutableSql(builder.SqlFailRentedTask);
        string handledSql = ExecutableSql(builder.SqlFailRentedTaskHandled);

        Assert.Contains(settings.Error.TableName, defaultSql, StringComparison.Ordinal);
        Assert.Contains("ON CONFLICT DO NOTHING", defaultSql, StringComparison.Ordinal);
        Assert.DoesNotContain(settings.Error.TableName, handledSql, StringComparison.Ordinal);

        foreach (string sql in new[] { defaultSql, handledSql })
        {
            string compact = sql.Replace(" ", string.Empty);
            Assert.Contains("FORUPDATE", compact, StringComparison.Ordinal);
            Assert.Contains("INSERTINTO" + settings.GetQualifiedDeliveryTableName().Replace(" ", string.Empty), compact, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("delivery_id=inserted.delivery_id", compact.ToLowerInvariant(), StringComparison.Ordinal);
            Assert.Contains("=t." + settings.TaskQueue.Fields.DeliveryAttempt + "+1", compact.ToLowerInvariant(), StringComparison.Ordinal);
            Assert.Contains(SqlParam.CreatedAt, sql, StringComparison.Ordinal);
            Assert.DoesNotContain("@persist_error", sql, StringComparison.Ordinal);
        }

        Assert.Contains(SqlParam.ErrorCreatedAt, defaultSql, StringComparison.Ordinal);
        Assert.DoesNotContain(SqlParam.ErrorCreatedAt, handledSql, StringComparison.Ordinal);
    }

    [Fact]
    public void SqlCreateOffsetTable_HasLegacyUuidAndLiveSeqCursor()
    {
        // C2 expand: the old group_offset (UUID v7) stays for rolling upgrades and is dropped by
        // a later contract version; the live cursor is group_offset_seq (BIGINT, a msg_seq).
        // Any regression that returns the loader to reading the UUID column must fail here.
        var sql = ExecutableSql(Create().SqlCreateOffsetTable);

        Assert.Contains("group_offset UUID NOT NULL DEFAULT", sql, StringComparison.Ordinal);
        Assert.Contains("group_offset_seq BIGINT NOT NULL DEFAULT 0", sql, StringComparison.Ordinal);
    }

    [Fact]
    public void OffsetTemplates_ReadAndWriteTheSeqColumn()
    {
        // SqlSelectOffset/SqlUpdateOffset/SqlInitOffset must touch the BIGINT cursor column. The
        // legacy UUID column is never read or written by this version: the migration translates it
        // into group_offset_seq and leaves the old value for binaries still running a rollout.
        var builder = Create();

        Assert.Contains("SELECT group_offset_seq\nFROM", ExecutableSql(builder.SqlSelectOffset), StringComparison.Ordinal);
        Assert.Contains("group_offset_seq=@offset", ExecutableSql(builder.SqlUpdateOffset), StringComparison.Ordinal);
        Assert.Contains("group_offset_seq", ExecutableSql(builder.SqlInitOffset), StringComparison.Ordinal);

        Assert.DoesNotContain("SELECT group_offset\nFROM", ExecutableSql(builder.SqlSelectOffset), StringComparison.Ordinal);
        Assert.DoesNotContain("group_offset=", ExecutableSql(builder.SqlUpdateOffset), StringComparison.Ordinal);
    }

    [Fact]
    public void LegacyCursorTranslation_IsGuardedAndConservative()
    {
        // The automatic translation must never skip a message the old binaries had not yet
        // materialized. It therefore takes the MIN seq among messages above the legacy UUID cursor
        // and steps one below it: when the historical msg_id order and the DB-assigned msg_seq order
        // disagree, the result can replay already-processed messages (at-least-once) but cannot lose
        // an unprocessed one. MAX(...) below the floor would be the opposite trade-off.
        var sql = ExecutableSql(Create().SqlTranslateLegacyCursors);

        Assert.Contains("MIN(m.msg_seq)", sql, StringComparison.Ordinal);
        Assert.Contains("FILTER (WHERE m.msg_id>o.group_offset)", sql, StringComparison.Ordinal);
        Assert.Contains("MAX(m.msg_seq)", sql, StringComparison.Ordinal);
        Assert.Contains("COALESCE(", sql, StringComparison.Ordinal);

        // "Only when necessary": an untranslated live cursor with a non-empty legacy one.
        Assert.Contains("WHERE group_offset_seq=0", sql, StringComparison.Ordinal);
        Assert.Contains("AND group_offset<>'00000000-0000-0000-0000-000000000000'", sql, StringComparison.Ordinal);

        // The message table (or its msg_seq column) may not be there yet when this table's
        // post-hook runs; the guard keeps the statement from referencing a missing column.
        Assert.Contains("information_schema.columns", sql, StringComparison.Ordinal);
    }

    [Fact]
    public void LegacyCursorTranslation_EscapesApostrophesInConfiguredNames()
    {
        // The guard is the only template that embeds schema/table/column names as single-quoted
        // literals. ValidateName rejects separators and line breaks but deliberately allows an
        // apostrophe (a legal character in a PostgreSQL name), so the literal has to double it.
        var settings = new PgOutboxTableSettings { DatabaseSchemaName = "o'brien" };
        settings.Message.TableName = "msg'$";

        var sql = new SqlOutboxBuilder(settings).SqlTranslateLegacyCursors;

        Assert.Contains("table_schema = 'o''brien'", sql, StringComparison.Ordinal);
        Assert.Contains("table_name = 'msg''$'", sql, StringComparison.Ordinal);
    }

    [Fact]
    public void SqlLoadConsumerGroup_CursorLivesOnMsgSeq()
    {
        // C2 regression pin: the load query must select/order/return the database-assigned
        // msg_seq, never the application-minted msg_id. A future "simplification" back to
        // msg_id reopens the skewed-clock message loss the column exists to prevent.
        var sql = ExecutableSql(Create().SqlLoadConsumerGroup);

        Assert.DoesNotContain("msg_id>@offset", sql, StringComparison.Ordinal);
        Assert.Contains("msg_seq>@offset", sql, StringComparison.Ordinal);
        Assert.Contains("ORDER BY msg_seq", sql, StringComparison.Ordinal);
        Assert.Contains("RETURNING msg_seq", sql, StringComparison.Ordinal);
    }

    [Fact]
    public void SqlLoadConsumerGroup_ReturnsSeqAsNewOffset()
    {
        // The SELECT above the CTE feeds reader.GetInt64(1) in the loader — renaming max_id
        // back to a UUID shape or dropping the DESC LIMIT 1 would be silent corruption here.
        var sql = ExecutableSql(Create().SqlLoadConsumerGroup);

        Assert.Contains("max_seq", sql, StringComparison.Ordinal);
        Assert.Contains("ORDER BY msg_seq DESC LIMIT 1", sql, StringComparison.Ordinal);
    }

    [Fact]
    public void SqlBulkMsgCopy_DoesNotListMsgSeq()
    {
        // msg_seq is BIGSERIAL: COPY omits it deliberately so the database's nextval assigns
        // insertion order. An app-supplied msg_seq would let writer clocks order the cursor.
        var sql = ExecutableSql(Create().SqlBulkMsgCopy);

        Assert.DoesNotContain("msg_seq", sql, StringComparison.Ordinal);
        Assert.Contains("msg_trace_id", sql, StringComparison.Ordinal);
    }

    [Fact]
    public void MessageFields_IncludeMsgTraceId()
    {
        var sql = ExecutableSql(string.Join('\n', new PgOutboxTableSettings().Message.Fields.All()));

        Assert.Contains("msg_trace_id UUID NOT NULL", sql, StringComparison.Ordinal);
    }

    [Fact]
    public void Upgrade_AddsTraceIdColumnIdempotently()
    {
        // Same add-post-sql hook as msg_seq: an existing deployment gains the column on the next
        // migration pass, a fresh database treats the statement as a no-op. No trace index — the
        // lookup is bounded by tenant + window, the Bulk/Readme rule against new __msg$ indexes.
        var builder = Create();

        Assert.Contains("ADD COLUMN IF NOT EXISTS msg_trace_id UUID NOT NULL", builder.SqlAddTraceIdColumnToMsgTable, StringComparison.Ordinal);
        Assert.DoesNotContain("CREATE INDEX", builder.SqlAddTraceIdColumnToMsgTable, StringComparison.Ordinal);
    }

    [Fact]
    public void MessageFields_IncludeMsgSeqAsBigSerial()
    {
        var sql = ExecutableSql(string.Join('\n', new PgOutboxTableSettings().Message.Fields.All()));

        Assert.Contains("msg_seq BIGSERIAL NOT NULL", sql, StringComparison.Ordinal);
    }

    [Fact]
    public void TaskQueueFields_IncludeMsgSeqDenormalized()
    {
        var sql = ExecutableSql(string.Join('\n', new PgOutboxTableSettings().TaskQueue.Fields.All()));

        Assert.Contains("msg_seq BIGINT NOT NULL DEFAULT 0", sql, StringComparison.Ordinal);
    }

    [Fact]
    public void UpgradeBlocks_AddMsqSeqAndOffsetSeqIdempotently()
    {
        // C14-style upgrade hook: ADD COLUMN IF NOT EXISTS on msg/task/offset tables, so an
        // existing deployment's schema catches up on the next migration pass and fresh databases
        // treat the statement as a no-op. Must stay idempotent — a re-run may never error.
        var builder = Create();

        Assert.Contains("ADD COLUMN IF NOT EXISTS msg_seq BIGSERIAL NOT NULL", builder.SqlAddMsgSeqColumnToMsgTable, StringComparison.Ordinal);
        Assert.Contains("ADD COLUMN IF NOT EXISTS msg_seq BIGINT NOT NULL DEFAULT 0", builder.SqlAddMsgSeqColumnToTaskTable, StringComparison.Ordinal);
        Assert.Contains("ADD COLUMN IF NOT EXISTS group_offset_seq BIGINT NOT NULL DEFAULT 0", builder.SqlAddGroupOffsetSeqColumnToOffsetTable, StringComparison.Ordinal);
    }

    [Fact]
    public void TaskQueueUpgrade_FromClean022_DoesNotRewriteTasksOrCreateMarkerTables()
    {
        var sql = ExecutableSql(Create().SqlAddMsgSeqColumnToTaskTable);

        Assert.DoesNotContain("CREATE TABLE", sql, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("UPDATE ", sql, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("CREATE SEQUENCE", sql, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void DateFloorResolver_UsesConservativeMinimumAboveTheFloor()
    {
        // msg_seq order need not match msg_created_at order when clocks skew. MAX(seq)
        // below the floor could skip an above-floor row with a lower seq; the conservative
        // boundary is MIN(seq) among rows at/above the floor minus one, with MAX(seq) only as
        // the fallback when nothing qualifies yet.
        var dateFloor = Create().SqlResolveDateFloor;
        Assert.Contains("MIN(", dateFloor, StringComparison.Ordinal);
        Assert.Contains("MAX(", dateFloor, StringComparison.Ordinal);
        Assert.Contains("COALESCE(", dateFloor, StringComparison.Ordinal);
        Assert.Contains(">=@flr_date", dateFloor, StringComparison.Ordinal);
    }

    [Fact]
    public void SqlCreateTaskRentIndex_IsPartialOnRentableStatuses()
    {
        var settings = new PgOutboxTableSettings();
        var sql = ExecutableSql(Create().SqlCreateTaskRentIndex);

        Assert.Contains("CREATE INDEX IF NOT EXISTS", sql, StringComparison.Ordinal);
        Assert.Contains(settings.TaskQueue.TableName, sql, StringComparison.Ordinal);
        Assert.Contains(settings.TaskQueue.Fields.TaskId, sql, StringComparison.Ordinal);
        Assert.Contains("WHERE", sql, StringComparison.Ordinal);
        Assert.Contains($"{(int)DeliveryStatusCode.Pending},{(int)DeliveryStatusCode.Processing},{(int)DeliveryStatusCode.Postpone},{(int)DeliveryStatusCode.Retry},{(int)DeliveryStatusCode.Warn}", sql, StringComparison.Ordinal);
        Assert.False(settings.TaskQueue.CreateRentIndex);
    }

    [Fact]
    public void SqlLoadConsumerGroup_InsertsMsgSeqIntoTaskTable()
    {
        // The denormalized task.msg_seq (RETURNING depends on it) must be in the INSERT column
        // list and the SELECT list — "сделай рядом ещё колонку с bigint".
        var sql = ExecutableSql(Create().SqlLoadConsumerGroup);

        // The trailing-comma SELECT list references it as its own column (",msg_seq")…
        Assert.Contains(",msg_seq", sql, StringComparison.Ordinal);
        // …while the INSERT column list carries it immediately after msg_id.
        Assert.Contains("msg_id,\n    msg_seq", sql, StringComparison.Ordinal);
    }

    [Fact]
    public void NoTemplateUsesTheAmbiguousToDateParameter()
    {
        // @to meant three different things depending on which statement was running. It must
        // not come back: window bounds are @win_from/@win_to, the re-rent cutoff is @rty_at.
        // (@frm deliberately survives — it is a genuine lookback floor in SqlExtendDelivery
        // and SqlFinishDelivery, where the lower bound is a retention horizon rather than a
        // window edge. Only the three-way ambiguity is gone.)
        // Asserted against the literal because the constant itself is gone — that is the point.
        foreach (var (name, sql) in AllTemplates(Create()))
        {
            var executable = ExecutableSql(sql);
            Assert.DoesNotContain("@to", executable, StringComparison.Ordinal);
            Assert.True(executable.Trim().Length > 0, name);
        }
    }

    [Fact]
    public void WindowParametersAreNamedAsDocumented()
    {
        // C8: the semantics table in the SqlOutboxBuilder header must match the actual SQL.
        // Each name here is asserted because each one tempted a "cleanup" — collapsing two
        // of them back into @to/@frm reintroduces the ambiguity the rename removed.
        // Concatenating every template (not a hand-picked subset) keeps the window names
        // pinned wherever they actually appear — @win_to lives in SqlLoadConsumerGroup,
        // @win_from in the lock/load selects, @rty_at in SqlLockAndSelect.
        var distinct = new StringBuilder();
        foreach (var (_, sql) in AllTemplates(Create())) distinct.Append(ExecutableSql(sql));

        Assert.Contains("@win_from", distinct.ToString(), StringComparison.Ordinal);
        Assert.Contains("@win_to", distinct.ToString(), StringComparison.Ordinal);
        Assert.Contains("@rty_at", distinct.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("@to", distinct.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void BulkStatements_ParameterPerRowRatio_Is8And4_Not16()
    {
        // M8/Q4 ground truth for the batch-size cap. The old SqlCacheSplitter comment claimed
        // "~16 SQL parameters per element" — the actual ratio is 8 indexed params per row and
        // 4 common in SqlFinishDelivery, and 4 per row (no common) in SqlError. A 512-row chunk
        // therefore binds 8×512+4 = 4100 Npgsql parameters in the finish statement and 4×512 =
        // 2048 in the error statement: 6% / 3% of PostgreSQL's 65535-per-statement limit.
        // (That is why we count *distinct* parameter names: @tnt/@gr/@trn are deliberately
        // reused in every VALUES row, which costs nothing — a repeated name is the same bound
        // parameter — but would corrupt a "count of @"-style tally. The old comment counted
        // "elements", and the "~16" figure is wrong by a factor of 2-4.)
        var builder = Create();

        Assert.Equal(4100, CountDistinctParams(ExecutableSql(builder.SqlFinishDelivery(512))));
        Assert.Equal(2048, CountDistinctParams(ExecutableSql(builder.SqlError(512))));
        // Sanity on the ratio itself: the cap is a multiple of the per-row ratio.
        Assert.Equal(8, (CountDistinctParams(ExecutableSql(builder.SqlFinishDelivery(512))) - 4) / 512);
        Assert.Equal(4, CountDistinctParams(ExecutableSql(builder.SqlError(512))) / 512);
    }

    [Fact]
    public void SqlParamWindowNamesAreAsDocumented()
    {
        Assert.Equal("@win_from", SqlParam.WindowFrom);
        Assert.Equal("@win_to", SqlParam.WindowTo);
        Assert.Equal("@rty_at", SqlParam.RetryAfter);
    }

    [Fact]
    public void SqlCreateMsgCursorIndex_IsARootLevelIndexOnMsgSeqOnly()
    {
        // The cursor read used to Seq Scan every daily leaf inside the window on every poll —
        // including the ones that find the queue empty (measured on 7 × 40k rows: 56.8 ms and
        // 10 377 shared buffers, against 0.166 ms and 14 buffers with this index).
        //
        // Only msg_seq: tenant_id and msg_part are the LIST partition keys, so every row of a leaf
        // already satisfies them and their selectivity inside the leaf is zero. Prefixing the key
        // with them widened the index from 6.1 MB to 11 MB and cost 21 buffers per poll against 14,
        // without changing the plan — hence the narrower key is pinned here.
        var sql = ExecutableSql(Create().SqlCreateMsgCursorIndex);

        Assert.Contains("CREATE INDEX IF NOT EXISTS \"ix_outbox__msg$_cursor\"", sql, StringComparison.Ordinal);
        Assert.Contains("ON \"public\".\"outbox__msg$\"", sql, StringComparison.Ordinal);
        Assert.Contains("msg_seq", sql, StringComparison.Ordinal);

        // Exactly one column: the statement contains no comma at all, and neither partition key
        // appears in it.
        Assert.DoesNotContain(",", sql, StringComparison.Ordinal);
        Assert.DoesNotContain("tenant_id", sql, StringComparison.Ordinal);
        Assert.DoesNotContain("msg_part", sql, StringComparison.Ordinal);

        // CONCURRENTLY is not supported on a partitioned table; the hook runs under the migration job.
        Assert.DoesNotContain("CONCURRENTLY", sql, StringComparison.Ordinal);
    }

    [Fact]
    public void SqlLockPublishParts_TakesTheLocksInAStableOrder()
    {
        // The lock is what keeps msg_seq order equal to commit order inside a (tenant, part) — see
        // PublishPartLockTests for the behaviour. The shape matters too:
        //   * the two-int form keeps it out of the cursor lock's space;
        //   * ORDER BY before the lock call is what prevents a deadlock between two publishers that
        //     share several parts, and MATERIALIZED is what stops the planner from evaluating the
        //     lock call before the sort.
        var sql = ExecutableSql(Create().SqlLockPublishParts);

        Assert.Contains("pg_advisory_xact_lock", sql, StringComparison.Ordinal);
        Assert.Contains("MATERIALIZED", sql, StringComparison.Ordinal);
        Assert.Contains("ORDER BY 1", sql, StringComparison.Ordinal);
        Assert.Contains("@lck_keys", sql, StringComparison.Ordinal);
        Assert.Contains("@lck_ns", sql, StringComparison.Ordinal);
    }

    [Fact]
    public void TrackingTemplates_RequireTenantAndWindow_AndRequeueSparesRentableTasks()
    {
        // Every tracking template is list-partitioned by tenant and by day: losing the tenant or the
        // window turns a point lookup into a scan of every leaf the outbox owns. Requeue must never
        // reset a task the pipeline can still rent (Pending/Processing/Postpone/Retry/Warn) — that
        // would steal a live lease or cancel a scheduled retry.
        var builder = Create();

        foreach (var (name, sql) in AllTrackingTemplates(builder))
        {
            var executable = ExecutableSql(sql);

            // __error$ has no tenant column at all: it is partitioned by day only and reached by the
            // error id. Every other template must carry the tenant or it loses partition pruning.
            if (name != nameof(builder.SqlTrackErrors))
                Assert.Contains(SqlParam.TenantId, executable, StringComparison.Ordinal);

            Assert.Contains(SqlParam.WindowFrom, executable, StringComparison.Ordinal);
            Assert.Contains(SqlParam.WindowTo, executable, StringComparison.Ordinal);
            Assert.True(executable.Trim().Length > 0, name);
        }

        Assert.Contains(
            "LEFT JOIN",
            ExecutableSql(builder.SqlTrackMessagesByPayload),
            StringComparison.Ordinal);

        Assert.Contains(
            SqlParam.CursorSeq,
            ExecutableSql(builder.SqlTrackSearch),
            StringComparison.Ordinal);

        foreach (var sql in new[] { builder.SqlBulkMsgCopy, builder.SqlLockAndSelect, builder.SqlExtendDelivery, builder.SqlTrackBacklog })
            Assert.DoesNotContain("__sa_requeue", sql, StringComparison.Ordinal);

        var requeue = ExecutableSql(builder.SqlRequeueByPayload.Insert);

        Assert.DoesNotContain("__sa_requeue", requeue, StringComparison.Ordinal);
        Assert.Contains("-nextval(", requeue, StringComparison.Ordinal);
        Assert.Contains("pg_get_serial_sequence(", requeue, StringComparison.Ordinal);
        Assert.Contains("IN (200,201,202,203,204,299,301,410,500", requeue, StringComparison.Ordinal);

        Assert.DoesNotContain("DELETE", requeue, StringComparison.OrdinalIgnoreCase);
    }

    private static (string Name, string Sql)[] AllTrackingTemplates(SqlOutboxBuilder b) => new (string, string)[]
    {
        (nameof(b.SqlTrackMessagesByPayload), b.SqlTrackMessagesByPayload),
        (nameof(b.SqlTrackMessagesByPayloadAndPart), b.SqlTrackMessagesByPayloadAndPart),
        (nameof(b.SqlTrackMessagesByPayloads), b.SqlTrackMessagesByPayloads),
        (nameof(b.SqlTrackMessagesByPayloadsAndPart), b.SqlTrackMessagesByPayloadsAndPart),
        (nameof(b.SqlTrackMessageById), b.SqlTrackMessageById),
        (nameof(b.SqlTrackMessagesByTraceId), b.SqlTrackMessagesByTraceId),
        (nameof(b.SqlTrackMessagesByPayloadNoTask), b.SqlTrackMessagesByPayloadNoTask),
        (nameof(b.SqlTrackMessagesByPayloadAndPartNoTask), b.SqlTrackMessagesByPayloadAndPartNoTask),
        (nameof(b.SqlTrackMessagesByPayloadsNoTask), b.SqlTrackMessagesByPayloadsNoTask),
        (nameof(b.SqlTrackMessagesByPayloadsAndPartNoTask), b.SqlTrackMessagesByPayloadsAndPartNoTask),
        (nameof(b.SqlTrackMessageByIdNoTask), b.SqlTrackMessageByIdNoTask),
        (nameof(b.SqlTrackMessagesByTraceIdNoTask), b.SqlTrackMessagesByTraceIdNoTask),
        (nameof(b.SqlTrackHistory), b.SqlTrackHistory),
        (nameof(b.SqlTrackCounts), b.SqlTrackCounts),
        (nameof(b.SqlTrackSearch), b.SqlTrackSearch),
        (nameof(b.SqlTrackErrors), b.SqlTrackErrors),
        (nameof(b.SqlTrackPayload), b.SqlTrackPayload),
        (nameof(b.SqlTrackPayloadNoType), b.SqlTrackPayloadNoType),
        (nameof(b.SqlRequeueByPayload), b.SqlRequeueByPayload.Insert),
        (nameof(b.SqlRequeueByMessageId), b.SqlRequeueByMessageId.Insert),
        (nameof(b.SqlRequeueByTaskId), b.SqlRequeueByTaskId.Insert),
    };

    private static int CountDistinctParams(string sql)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var token in sql.Split(' ', ',', '(', ')', '=', '<', '>', ';', '\n', '\r'))
        {
            if (token.StartsWith('@')) names.Add(token);
        }
        return names.Count;
    }

    private static (string Name, string Sql)[] AllTemplates(SqlOutboxBuilder b) =>
    [
        (nameof(b.SqlBulkMsgCopy), b.SqlBulkMsgCopy),
        (nameof(b.SqlLockAndSelect), b.SqlLockAndSelect),
        (nameof(b.SqlExtendDelivery), b.SqlExtendDelivery),
        (nameof(b.SqlCreateTypeTable), b.SqlCreateTypeTable),
        (nameof(b.SqlSelectType), b.SqlSelectType),
        (nameof(b.SqlSelectTenant), b.SqlSelectTenant),
        (nameof(b.SqlInsertType), b.SqlInsertType),
        (nameof(b.SqlCreateOffsetTable), b.SqlCreateOffsetTable),
        (nameof(b.SqlSelectOffset), b.SqlSelectOffset),
        (nameof(b.SqlUpdateOffset), b.SqlUpdateOffset),
        (nameof(b.SqlInitOffset), b.SqlInitOffset),
        (nameof(b.SqlLockOffset), b.SqlLockOffset),
        (nameof(b.SqlLockPublishParts), b.SqlLockPublishParts),
        (nameof(b.SqlLoadConsumerGroup), b.SqlLoadConsumerGroup),
        (nameof(b.SqlResolveDateFloor), b.SqlResolveDateFloor),
        (nameof(b.SqlAddMsgSeqColumnToMsgTable), b.SqlAddMsgSeqColumnToMsgTable),
        (nameof(b.SqlAddMsgSeqColumnToTaskTable), b.SqlAddMsgSeqColumnToTaskTable),
        (nameof(b.SqlAddGroupOffsetSeqColumnToOffsetTable), b.SqlAddGroupOffsetSeqColumnToOffsetTable),
        (nameof(b.SqlTranslateLegacyCursors), b.SqlTranslateLegacyCursors),
        (nameof(b.SqlAddTraceIdColumnToMsgTable), b.SqlAddTraceIdColumnToMsgTable),
        (nameof(b.SqlCreateMsgCursorIndex), b.SqlCreateMsgCursorIndex),
        (nameof(b.SqlSelectFutureLoadDays), b.SqlSelectFutureLoadDays),
        (nameof(b.SqlFailRentedTask), b.SqlFailRentedTask),
        (nameof(b.SqlFailRentedTaskHandled), b.SqlFailRentedTaskHandled),
        (nameof(b.SqlError), b.SqlError(1)),
        (nameof(b.SqlFinishDelivery), b.SqlFinishDelivery(1)),
        .. AllTrackingTemplates(b),
    ];
}
