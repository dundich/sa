using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Sa.Data.PostgreSql;
using Sa.Data.PostgreSql.Fixture;
using Sa.Outbox.Delivery;
using Sa.Outbox.PlugServices;
using Sa.Outbox.PostgreSql;
using Sa.Outbox.PostgreSql.Configuration;
using Sa.Outbox.PostgreSql.Partitional;
using Sa.Outbox.PostgreSql.Services;
using Sa.Outbox.PostgreSql.Tracking;
using Sa.Partitional.PostgreSql;

namespace Sa.Outbox.PostgreSqlTests;

public sealed class ProtectedCleanupTests(ProtectedCleanupTests.Fixture fixture) : IClassFixture<ProtectedCleanupTests.Fixture>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class Consumer : IBatchConsumer<TestMessage>
    {
        public ValueTask ConsumeAsync(OutboxConsumerSettings settings, OutboxMessageFilter filter,
            ReadOnlyMemory<IOutboxContextOperations<TestMessage>> messages, CancellationToken cancellationToken)
            => ValueTask.CompletedTask;
    }

    public sealed class Fixture : PgDataSourceFixture
    {
        public Fixture()
        {
            Services.AddSaOutbox(b => b.WithTenants((_, tenants) => tenants.WithTenantIds(1))
                .WithDeliveries(d => d.AddBatchConsumer<Consumer, TestMessage>("g1")))
                .AddSaOutboxUsingPostgreSql(pg => pg.WithDataSource(ds => ds.Options(o => o.Configure(s => s.ConnectionString = ConnectionString)))
                    .WithMessageSerializer(_ => OutboxMessageSerializer.Instance)
                    .WithSchema("protected_outbox")
                    .WithPartitions(p =>
                    {
                        p.Message.ByDay().ArchiveAfter(TimeSpan.Zero).ToSchema("cold").RequireCompletedDeliveries();
                        p.TaskQueue.ByDay().DropAfter(TimeSpan.Zero).RequireCompletedTasks();
                    }));
        }
    }

    [Fact]
    public async Task TaskRemovalWaitsForProtectedMessageRetirement()
    {
        var provider = fixture.ServiceProvider;
        var tables = provider.GetRequiredService<PgOutboxTableSettings>();
        var manager = provider.GetRequiredKeyedService<IPartitionManager>(OutboxScope.DefaultKey);
        var day = DateTimeOffset.FromUnixTimeSeconds(1704067200);
        await manager.MigrateAsync([day, day.AddDays(1)], Ct);
        string msg = tables.GetQualifiedMsgTableName();
        string tasks = tables.GetQualifiedTaskTableName();
        await using var connection = await fixture.DataSource.OpenDbConnectionAsync(Ct);
        async Task Execute(string sql)
        {
            await using var cmd = new NpgsqlCommand(sql, connection);
            await cmd.ExecuteNonQueryAsync(Ct);
        }
        await Execute($"""
            INSERT INTO {tables.GetQualifiedTypeTableName()} VALUES(42,'TestMessage');
            INSERT INTO {msg}(tenant_id,msg_part,msg_payload_type,msg_created_at,msg_payload)
                VALUES(1,'root',42,1704067200,'');
            INSERT INTO {tables.GetQualifiedOffsetTableName()}(tenant_id,consumer_group,group_offset_seq) VALUES(1,'g1',1);
            INSERT INTO {tasks}(tenant_id,consumer_group,msg_seq,msg_part,msg_payload_type,msg_created_at,task_created_at)
                SELECT 1,'g1',msg_seq,msg_part,msg_payload_type,msg_created_at,1704153600 FROM {msg};
            """);
        var plan = await manager.PlanCleanupAsync(tables.Message.TableName, Ct).ToListAsync(Ct);
        Assert.Contains(plan, item => item.Reason == "unfinished_task");
        Assert.Equal(1, (await manager.CleanAsync(tables.TaskQueue.TableName, Ct)).Blocked);
        Assert.Equal(1, (await manager.CleanAsync(tables.Message.TableName, Ct)).Blocked);
        await Execute($"UPDATE {tasks} SET delivery_status_code=104");
        Assert.Equal(1, (await manager.CleanAsync(tables.Message.TableName, Ct)).Blocked);
        await Execute($"UPDATE {tasks} SET delivery_status_code=200,delivery_id=1");
        Assert.Contains(await manager.PlanCleanupAsync(tables.TaskQueue.TableName, Ct).ToListAsync(Ct),
            item => item.Reason == "message_still_active");
        Assert.Equal(1, (await manager.CleanAsync(tables.TaskQueue.TableName, Ct)).Blocked);
        // An extra replica registers a group before its first cursor/task. Never infer
        // completeness from only the local consumer registrations.
        var other = new OutboxRetirementGuard(tables, [new("root", "TestMessage", "g2")], true);
        await Execute(other.RegisterRoutesSql);
        Assert.Equal("subscription_mismatch", (await manager.PlanCleanupAsync(tables.Message.TableName, Ct).SingleAsync(Ct)).Reason);
        Assert.Equal(1, (await manager.CleanAsync(tables.Message.TableName, Ct)).Blocked);
        await Execute("DELETE FROM protected_outbox.__sa_outbox_routes WHERE grp='g2'");
        await VerifyClosingAsync(tables, manager, day, connection);
        // Even a persisted proof must not mask an unfinished primary.
        await Execute($"UPDATE {tasks} SET delivery_status_code=104 WHERE task_id=1");
        Assert.Equal("unfinished_task", (await manager.PlanCleanupAsync(tables.Message.TableName, Ct).SingleAsync(Ct)).Reason);
        Assert.Equal(1, (await manager.CleanAsync(tables.Message.TableName, Ct)).Blocked);
        await Execute($"UPDATE {tasks} SET delivery_status_code=200 WHERE task_id=1");
        var maintenance = provider.GetRequiredService<IPgOutboxMessageMaintenance>();
        Assert.Equal(1, (await maintenance.RequeueTaskAsync(1, 1, day, cancellationToken: Ct)).Created);
        var next = await manager.PlanCleanupAsync(tables.Message.TableName, Ct).SingleAsync(Ct);
        Assert.Equal("cached", next.Reason);
        Assert.Equal(1, (await manager.CleanAsync(tables.Message.TableName, Ct)).Archived);
        var expired = await maintenance.RequeueTaskAsync(1, 1, day, cancellationToken: Ct);
        Assert.Equal(1, expired.MessageExpired);
        Assert.Equal(0, expired.Created);

        Assert.Equal(1, (await manager.CleanAsync(tables.TaskQueue.TableName, Ct)).Dropped);
        await using var parentCheck = new NpgsqlCommand($"SELECT parent_task_id FROM {tasks} WHERE task_id>1", connection);
        Assert.Equal(1L, await parentCheck.ExecuteScalarAsync(Ct));
        parentCheck.CommandText = $"SELECT count(*) FROM {tasks} WHERE task_id=1";
        Assert.Equal(0L, await parentCheck.ExecuteScalarAsync(Ct));

        var delivery = provider.GetRequiredService<IOutboxDeliveryManager>();
        var filter = TestOutboxHost.Filter("g1", "expired", TimeProvider.System.GetUtcNow(), part: "root");
        var buffer = new IOutboxContextOperations<TestMessage>[1];
        await Assert.ThrowsAsync<ArgumentException>(() => delivery.RentDelivery<TestMessage>(buffer, TimeSpan.FromMinutes(1),
            filter with { Part = "other" }, Ct));
        // A missing payload column must abort the statement, not classify a missing payload.
        await Execute($"ALTER TABLE {tables.GetQualifiedMsgTableName()} RENAME COLUMN msg_payload TO unavailable_payload");
        try
        {
            await Assert.ThrowsAsync<PostgresException>(() =>
                delivery.RentDelivery<TestMessage>(buffer, TimeSpan.FromMinutes(1), filter, Ct));
        }
        finally
        {
            await Execute($"ALTER TABLE {tables.GetQualifiedMsgTableName()} RENAME COLUMN unavailable_payload TO msg_payload");
        }
        await using var check = new NpgsqlCommand($"SELECT count(*) FROM {tasks} WHERE parent_task_id=1 AND delivery_status_code=0", connection);
        Assert.Equal(1L, await check.ExecuteScalarAsync(Ct));
        Assert.Equal(0, await delivery.RentDelivery<TestMessage>(buffer, TimeSpan.FromMinutes(1), filter, Ct));
        await using var outcome = new NpgsqlCommand($"SELECT delivery_status_code FROM {tasks} WHERE parent_task_id=1", connection);
        Assert.Equal(410, Convert.ToInt32(await outcome.ExecuteScalarAsync(Ct), System.Globalization.CultureInfo.InvariantCulture));
        outcome.CommandText = $"SELECT count(*) FROM {tables.GetQualifiedDeliveryTableName()} WHERE task_id=(SELECT task_id FROM {tasks} WHERE parent_task_id=1) AND delivery_status_code=410";
        Assert.Equal(1L, await outcome.ExecuteScalarAsync(Ct));
        Assert.Empty(await manager.PlanCleanupAsync(tables.Message.TableName, Ct).ToListAsync(Ct));
        await using var count = new NpgsqlCommand("SELECT count(*) FROM protected_outbox.__sa_outbox_snapshots", connection);
        Assert.Equal(0L, await count.ExecuteScalarAsync(Ct));
        count.CommandText = "SELECT to_regclass('protected_outbox.__sa_outbox_receipts') IS NULL AND to_regclass('protected_outbox.__sa_outbox_marks') IS NULL";
        Assert.True((bool)TestValue.Required((await count.ExecuteScalarAsync(Ct))));
        count.CommandText = "SELECT to_regclass('protected_outbox.__sa_requeue') IS NULL";
        Assert.True((bool)TestValue.Required((await count.ExecuteScalarAsync(Ct))));
        count.CommandText = $"SELECT count(*) FROM pg_indexes WHERE schemaname='protected_outbox' AND indexname='ix_{tables.TaskQueue.TableName}_unfinished'";
        Assert.Equal(0L, await count.ExecuteScalarAsync(Ct));

        await manager.EnsureRangeAsync(tables.TaskQueue.TableName, day.AddDays(1), [1, "g1"], Ct);
        await Execute($"""
            INSERT INTO {tasks}(tenant_id,consumer_group,msg_seq,msg_part,msg_payload_type,msg_created_at,task_created_at,delivery_status_code,msg_payload_id,delivery_id)
            VALUES(1,'g1',1,'root',42,1704067200,1704153600,200,'missing',1)
            """);
        Assert.Equal(0, (await maintenance.RequeueAsync("missing", 1, fromDate: day, toDate: day.AddDays(2), cancellationToken: Ct)).Created);
    }

    private async Task VerifyClosingAsync(PgOutboxTableSettings tables, IPartitionManager manager, DateTimeOffset day, NpgsqlConnection connection)
    {
        var guard = new OutboxRetirementGuard(tables, [new("root", "TestMessage", "g1")], true);
        var leaf = (await manager.PlanCleanupAsync(tables.Message.TableName, Ct).SingleAsync(Ct)).Partition;
        var part = new PartByRangeInfo
        {
            Id = leaf,
            PartBy = PgPartBy.Day,
            PartValues = new StrOrNum[] { 1, "root" },
            RootTableName = tables.GetQualifiedMsgTableName(),
            FromDate = day
        };
        async Task<string> Check(bool prepare)
        {
            await using var tx = await fixture.DataSource.BeginTransactionAsync(Ct);
            var context = new PartitionCleanupContext(tx, leaf, part, false);
            var result = await guard.CheckAsync(context, prepare, !prepare, Ct);
            if (prepare && result.Allowed) await tx.CommitAsync(Ct);
            return result.Reason;
        }
        Assert.Equal("complete", await Check(true));
        Assert.Equal("cached", await Check(false));
        await using var cursor = new NpgsqlCommand($"UPDATE {tables.GetQualifiedOffsetTableName()} SET group_offset_seq=0", connection);
        await cursor.ExecuteNonQueryAsync(Ct);
        Assert.Equal("proof_invalidated", await Check(false));
        cursor.CommandText = $"UPDATE {tables.GetQualifiedOffsetTableName()} SET group_offset_seq=1";
        await cursor.ExecuteNonQueryAsync(Ct);
        Assert.Equal("cached", await Check(false));
        // A late source update invalidates an already committed proof. The locked
        // stage cannot start another scan. A future pass arms the leaf again.
        await using var missing = new NpgsqlCommand($"DELETE FROM protected_outbox.__sa_outbox_snapshots WHERE leaf='{leaf}'::regclass", connection);
        Assert.Equal(1, await missing.ExecuteNonQueryAsync(Ct));
        await using var late = new NpgsqlCommand($"UPDATE {leaf} SET msg_payload='late'", connection);
        await late.ExecuteNonQueryAsync(Ct);
        missing.CommandText = $"SELECT dirty FROM protected_outbox.__sa_outbox_snapshots WHERE leaf='{leaf}'::regclass";
        Assert.True((bool)TestValue.Required((await missing.ExecuteScalarAsync(Ct))));
        Assert.Equal("proof_invalidated", await Check(false));
        await using (var arm = await fixture.DataSource.BeginTransactionAsync(Ct))
        {
            Assert.True((await guard.ArmAsync(new(arm, leaf, part, false), Ct)).Allowed);
            await arm.CommitAsync(Ct);
        }
        Assert.Equal("complete", await Check(true));
        await using (var writer = await connection.BeginTransactionAsync(Ct))
        {
            int key = OutboxTaskLoader.CalculateLockKey(new("g1", 1));
            await using var change = new NpgsqlCommand($"SELECT pg_advisory_xact_lock({key}::bigint)", connection, writer);
            await change.ExecuteNonQueryAsync(Ct);
            Assert.Equal("busy", await Check(false));
            await writer.RollbackAsync(Ct);
        }
        Assert.Equal("cached", await Check(false));
        // Change committed between the proof and DDL.
        await using var retry = new NpgsqlCommand($"UPDATE {tables.GetQualifiedTaskTableName()} SET delivery_status_code=104", connection);
        await retry.ExecuteNonQueryAsync(Ct);
        await using (var tx = await fixture.DataSource.BeginTransactionAsync(Ct))
        {
            var decision = await guard.ProtectRowsAsync(new(tx, leaf, part, false), Ct);
            Assert.False(decision.Allowed);
            Assert.Equal("unfinished_task", decision.Reason);
        }
        retry.CommandText = $"UPDATE {tables.GetQualifiedTaskTableName()} SET delivery_status_code=200";
        await retry.ExecuteNonQueryAsync(Ct);
        await using var final = await fixture.DataSource.BeginTransactionAsync(Ct);
        Assert.True((await guard.ProtectRowsAsync(new(final, leaf, part, false), Ct)).Allowed);
        retry.CommandText = $"SELECT 1 FROM {tables.GetQualifiedTaskTableName()} FOR UPDATE NOWAIT";
        var conflict = await Assert.ThrowsAsync<PostgresException>(() => retry.ExecuteNonQueryAsync(Ct));
        Assert.Equal(PostgresErrorCodes.LockNotAvailable, conflict.SqlState);
    }
}
