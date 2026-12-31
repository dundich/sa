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
/// future change that points the retry cutoff at <c>filter.NowDate</c> would look like a cleanup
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
        var sql = ExecutableSql(Create().SqlFinishDelivery);

        Assert.DoesNotContain("ON CONFLICT", sql, StringComparison.Ordinal);
        Assert.Contains("RETURNING", sql, StringComparison.Ordinal);
    }

    [Fact]
    public void SqlFinishDelivery_MatchesTheFullTaskKeyWithoutRangeScans()
    {
        var settings = new PgOutboxTableSettings();
        settings.TaskQueue.Fields.TaskId = "queue_id";
        settings.Delivery.Fields.TaskId = "logged_id";
        settings.TaskQueue.Fields.TaskCreatedAt = "queue_created";
        settings.Delivery.Fields.TaskCreatedAt = "logged_created";

        var sql = ExecutableSql(new SqlOutboxBuilder(settings).SqlFinishDelivery);

        Assert.Contains("task.queue_id=inserted.logged_id", sql, StringComparison.Ordinal);
        Assert.Contains("task.queue_created=inserted.logged_created", sql, StringComparison.Ordinal);
        Assert.DoesNotContain("BETWEEN", sql, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("SELECT min(", sql, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("SELECT max(", sql, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void SqlLockAndSelect_SelectsAndReturnsAscendingTaskIds()
    {
        var sql = ExecutableSql(Create().SqlLockAndSelect);
        Assert.Contains("ORDER BY t.task_id ASC", sql, StringComparison.Ordinal);
        Assert.Contains("ORDER BY ut.task_id ASC", sql, StringComparison.Ordinal);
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
    public void SqlLockAndSelect_KeepsLookbackAndRetryCutoffSeparate()
    {
        var sql = ExecutableSql(Create().SqlLockAndSelect).Replace(" ", string.Empty);

        Assert.Contains("task_created_at>=$5", sql, StringComparison.Ordinal);
        Assert.Contains("msg_created_at>=$5", sql, StringComparison.Ordinal);
        Assert.Contains("task_lock_expires_on<$6", sql, StringComparison.Ordinal);
        Assert.Contains("msg_created_at<=$6", sql, StringComparison.Ordinal);
    }

    [Fact]
    public void SqlLoadConsumerGroup_UsesOnlyLookbackLowerBound()
    {
        // Upper time bound must NOT gate cursor advancement: a message with a lower msg_seq and
        // a future msg_created_at would otherwise be skipped forever once a newer eligible row
        // advances the cursor. Batching is enforced by SqlLockAndSelect instead.
        var load = ExecutableSql(Create().SqlLoadConsumerGroup).Replace(" ", string.Empty);

        Assert.Contains("msg_created_at>=$5", load, StringComparison.Ordinal);
        Assert.Contains("($10ISNULLORmsg_created_at>=$10)", load, StringComparison.Ordinal);
        Assert.DoesNotContain("msg_created_at<", load, StringComparison.Ordinal);
    }

    [Fact]
    public void SqlLoadConsumerGroup_AnchorsFutureTaskToItsAvailabilityDay()
    {
        string load = ExecutableSql(Create().SqlLoadConsumerGroup).Replace(" ", string.Empty);
        string future = ExecutableSql(Create().SqlSelectFutureLoadDays).Replace(" ", string.Empty);

        Assert.Contains("GREATEST($6,msg_created_at)", load, StringComparison.Ordinal);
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
    public void SqlCreateOffsetTable_HasOnlySequenceCursor()
    {
        var sql = ExecutableSql(Create().SqlCreateOffsetTable);

        Assert.DoesNotContain("group_offset UUID NOT NULL DEFAULT", sql, StringComparison.Ordinal);
        Assert.Contains("group_offset_seq BIGINT NOT NULL DEFAULT 0", sql, StringComparison.Ordinal);
    }

    [Fact]
    public void OffsetTemplates_ReadAndWriteTheSeqColumn()
    {
        var builder = Create();

        Assert.Contains("SELECT group_offset_seq\nFROM", ExecutableSql(builder.SqlSelectOffset), StringComparison.Ordinal);
        Assert.Contains("group_offset_seq=@offset", ExecutableSql(builder.SqlUpdateOffset), StringComparison.Ordinal);
        Assert.Contains("group_offset_seq", ExecutableSql(builder.SqlInitOffset), StringComparison.Ordinal);

        Assert.DoesNotContain("SELECT group_offset\nFROM", ExecutableSql(builder.SqlSelectOffset), StringComparison.Ordinal);
        Assert.DoesNotContain("group_offset=", ExecutableSql(builder.SqlUpdateOffset), StringComparison.Ordinal);
    }

    [Fact]
    public void SqlLoadConsumerGroup_CursorLivesOnMsgSeq()
    {
        // C2 regression pin: the load query must select/order/return the database-assigned
        // msg_seq, never the application-minted msg_id. A future "simplification" back to
        // msg_id reopens the skewed-clock message loss the column exists to prevent.
        var sql = ExecutableSql(Create().SqlLoadConsumerGroup);

        Assert.DoesNotContain("msg_id>$8", sql, StringComparison.Ordinal);
        Assert.Contains("msg_seq>$8", sql, StringComparison.Ordinal);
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
    public void MessageFields_IncludeTraceContext()
    {
        var sql = ExecutableSql(string.Join('\n', new PgOutboxTableSettings().Message.Fields.All()));

        Assert.Contains("msg_trace_id UUID NOT NULL", sql, StringComparison.Ordinal);
        Assert.Contains("msg_span_id BIGINT NOT NULL", sql, StringComparison.Ordinal);
        Assert.Contains("msg_trace_flags SMALLINT NOT NULL", sql, StringComparison.Ordinal);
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

        Assert.Contains("msg_seq BIGINT NOT NULL", sql, StringComparison.Ordinal);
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
        Assert.DoesNotContain("msg_id", sql, StringComparison.Ordinal);
    }

    [Fact]
    public void NoTemplateUsesTheAmbiguousToDateParameter()
    {
        // Keep the overloaded @to placeholder out of all templates.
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
        // Backlog tracking shares the rental predicate but still binds by name.
        var backlog = ExecutableSql(Create().SqlTrackBacklog);
        Assert.Contains("task_created_at>=" + SqlParam.WindowFrom, backlog, StringComparison.Ordinal);
        Assert.DoesNotContain("$5", backlog, StringComparison.Ordinal);
        var distinct = new StringBuilder();
        foreach (var (_, sql) in AllTemplates(Create())) distinct.Append(ExecutableSql(sql));

        Assert.Contains("@win_from", distinct.ToString(), StringComparison.Ordinal);
        Assert.Contains("@win_to", distinct.ToString(), StringComparison.Ordinal);
        Assert.Contains("@rty_at", backlog, StringComparison.Ordinal);
        Assert.DoesNotContain("@to", distinct.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void DeliveryStatements_UseOnlyContiguousPositionalParameters()
    {
        var builder = Create();
        foreach (var (sql, count) in new[]
        {
            (builder.SqlFinishDelivery, 12),
            (builder.SqlLockAndSelect, 10),
            (builder.SqlLockAndSelectWithRetries, 11),
            (builder.SqlTaskFloor, 6),
            (builder.SqlCheckIdle, 10),
            (builder.SqlLoadConsumerGroup, 10)
        })
        {
            var executable = ExecutableSql(sql);
            Assert.DoesNotContain("@", executable, StringComparison.Ordinal);
            var positions = ParameterTokens(executable)
                .Where(token => token.StartsWith('$'))
                .Select(token => int.Parse(token.AsSpan(1), System.Globalization.CultureInfo.InvariantCulture))
                .Distinct().Order();
            Assert.Equal(Enumerable.Range(1, count), positions);
        }
    }

    [Fact]
    public void FinishDelivery_BindsEightArraysAndFourCommonParameters()
    {
        var builder = Create();
        string sql = ExecutableSql(builder.SqlFinishDelivery);
        Assert.Contains("FROM unnest($1, $2, $3, $4,", sql, StringComparison.Ordinal);
        Assert.Contains("$5, $6, $7, $8)", sql, StringComparison.Ordinal);
        Assert.Contains("task_transact_id=$12", sql, StringComparison.Ordinal);
        Assert.Equal(2048, CountDistinctParams(ExecutableSql(builder.SqlError(512))));
    }

    [Fact]
    public void SqlParamWindowNamesAreAsDocumented()
    {
        Assert.Equal("@win_from", SqlParam.WindowFrom);
        Assert.Equal("@win_to", SqlParam.WindowTo);
        Assert.Equal("@rty_at", SqlParam.RetryAfter);
    }

    [Fact]
    public void CursorReadsTheSequenceBeforeThePublisherSnapshot()
    {
        var builder = Create();
        string sql = ExecutableSql(builder.SqlLockOffset);
        int sequence = sql.IndexOf("pg_sequence_last_value", StringComparison.Ordinal);
        Assert.True(sequence > sql.IndexOf("pg_advisory_xact_lock", StringComparison.Ordinal));
        Assert.True(sql.IndexOf("pg_locks", StringComparison.Ordinal) > sequence);
        Assert.Contains("GROUP BY pid", sql, StringComparison.Ordinal);
        Assert.Contains(SqlParam.PartKey, sql, StringComparison.Ordinal);
        Assert.Contains("msg_seq<=$9", builder.SqlLoadConsumerGroup, StringComparison.Ordinal);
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
        Assert.Contains("parent_task_id IS NULL", requeue, StringComparison.Ordinal);
        Assert.DoesNotContain("nextval(", requeue, StringComparison.Ordinal);
        Assert.Contains("IN (200,201,202,203,204,299,301,410,500", requeue, StringComparison.Ordinal);

        Assert.DoesNotContain("DELETE", requeue, StringComparison.OrdinalIgnoreCase);
    }

    private static (string Name, string Sql)[] AllTrackingTemplates(SqlOutboxBuilder b) => new (string, string)[]
    {
        (nameof(b.SqlTrackMessagesByPayload), b.SqlTrackMessagesByPayload),
        (nameof(b.SqlTrackMessagesByPayloadAndPart), b.SqlTrackMessagesByPayloadAndPart),
        (nameof(b.SqlTrackMessagesByPayloads), b.SqlTrackMessagesByPayloads),
        (nameof(b.SqlTrackMessagesByPayloadsAndPart), b.SqlTrackMessagesByPayloadsAndPart),
        (nameof(b.SqlTrackMessageBySequence), b.SqlTrackMessageBySequence),
        (nameof(b.SqlTrackMessagesByTraceId), b.SqlTrackMessagesByTraceId),
        (nameof(b.SqlTrackMessagesByPayloadNoTask), b.SqlTrackMessagesByPayloadNoTask),
        (nameof(b.SqlTrackMessagesByPayloadAndPartNoTask), b.SqlTrackMessagesByPayloadAndPartNoTask),
        (nameof(b.SqlTrackMessagesByPayloadsNoTask), b.SqlTrackMessagesByPayloadsNoTask),
        (nameof(b.SqlTrackMessagesByPayloadsAndPartNoTask), b.SqlTrackMessagesByPayloadsAndPartNoTask),
        (nameof(b.SqlTrackMessageBySequenceNoTask), b.SqlTrackMessageBySequenceNoTask),
        (nameof(b.SqlTrackMessagesByTraceIdNoTask), b.SqlTrackMessagesByTraceIdNoTask),
        (nameof(b.SqlTrackHistory), b.SqlTrackHistory),
        (nameof(b.SqlTrackCounts), b.SqlTrackCounts),
        (nameof(b.SqlTrackSearch), b.SqlTrackSearch),
        (nameof(b.SqlTrackErrors), b.SqlTrackErrors),
        (nameof(b.SqlTrackPayload), b.SqlTrackPayload),
        (nameof(b.SqlTrackPayloadNoType), b.SqlTrackPayloadNoType),
        (nameof(b.SqlRequeueByPayload), b.SqlRequeueByPayload.Insert),
        (nameof(b.SqlRequeueBySequence), b.SqlRequeueBySequence.Insert),
        (nameof(b.SqlRequeueByTaskId), b.SqlRequeueByTaskId.Insert),
    };

    private static string[] ParameterTokens(string sql) => sql.Split(' ', ',', '(', ')', '=', '<', '>', ';', '\n', '\r');

    private static int CountDistinctParams(string sql)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var token in ParameterTokens(sql))
        {
            if (token.StartsWith('@')) names.Add(token);
        }
        return names.Count;
    }

    private static (string Name, string Sql)[] AllTemplates(SqlOutboxBuilder b) =>
    [
        (nameof(b.SqlBulkMsgCopy), b.SqlBulkMsgCopy),
        (nameof(b.SqlLockAndSelect), b.SqlLockAndSelect),
        (nameof(b.SqlCheckIdle), b.SqlCheckIdle),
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
        (nameof(b.SqlLockPublishPart), b.SqlLockPublishPart),
        (nameof(b.SqlSharedPublish), b.SqlSharedPublish),
        (nameof(b.SqlLoadConsumerGroup), b.SqlLoadConsumerGroup),
        (nameof(b.SqlResolveDateFloor), b.SqlResolveDateFloor),
        (nameof(b.SqlSelectFutureLoadDays), b.SqlSelectFutureLoadDays),
        (nameof(b.SqlFailRentedTask), b.SqlFailRentedTask),
        (nameof(b.SqlFailRentedTaskHandled), b.SqlFailRentedTaskHandled),
        (nameof(b.SqlError), b.SqlError(1)),
        (nameof(b.SqlFinishDelivery), b.SqlFinishDelivery),
        .. AllTrackingTemplates(b),
    ];
}
