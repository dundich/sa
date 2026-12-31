using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Sa.Data.PostgreSql;
using Sa.Data.PostgreSql.Fixture;
using Sa.Outbox;
using Sa.Outbox.Delivery;
using Sa.Outbox.Partitional;
using Sa.Outbox.PlugServices;
using Sa.Outbox.PostgreSql;
using Sa.Outbox.PostgreSql.Configuration;
using Sa.Outbox.PostgreSql.Services;
using Sa.Outbox.PostgreSql.SqlBuilder;
using Sa.Outbox.PostgreSql.Tracking;

namespace Sa.Outbox.PostgreSqlTests.Delivery;

/// <summary>
/// Future-dated messages are materialized immediately, so their task is anchored in the partition of
/// the message's availability day rather than today's. The task therefore survives a lookback window
/// shorter than the distance to the message and does not lose its partition before it is due.
/// </summary>
public class FutureDatedMessageTests(FutureDatedMessageTests.Fixture fixture)
    : IClassFixture<FutureDatedMessageTests.Fixture>
{
    private const int TenantId = 1;
    private const string Group = "future_group";
    private const string Part = "part";

    public sealed class Fixture : PgDataSourceFixture
    {
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData("future_messages", null)]
    [InlineData("future_custom_seq", "seq")]
    public async Task FutureMessages_BeyondLookback_AreRentableOnTheirDueDay(string schema, string? messageSequence)
    {
        DateTimeOffset now = new(2026, 5, 6, 10, 0, 0, TimeSpan.Zero);
        DateTimeOffset futureTen = now.AddDays(10);
        DateTimeOffset futureTwelve = now.AddDays(12);
        DateTimeOffset normalCreated = now.AddMinutes(-1);

        await using ServiceProvider provider = TestOutboxHost.Build(
            fixture.ConnectionString, schema, new FixedTimeProvider(now), messageSequence: messageSequence);

        PgOutboxTableSettings tables = provider.GetRequiredService<PgOutboxTableSettings>();
        var manager = provider.GetRequiredService<IOutboxDeliveryManager>();

        await TestOutboxHost.PublishAsync(
            provider,
            [new TestMessage { PayloadId = "normal", Content = "normal", TenantId = TenantId }],
            m => m.PayloadId,
            TenantId,
            Part,
            normalCreated,
            Ct);
        await TestOutboxHost.PublishAsync(
            provider,
            [new TestMessage { PayloadId = "future-10", Content = "ten days", TenantId = TenantId }],
            m => m.PayloadId,
            TenantId,
            Part,
            futureTen,
            Ct);
        await TestOutboxHost.PublishAsync(
            provider,
            [new TestMessage { PayloadId = "future-12", Content = "twelve days", TenantId = TenantId }],
            m => m.PayloadId,
            TenantId,
            Part,
            futureTwelve,
            Ct);

        OutboxMessageFilter todayFilter = TestOutboxHost.Filter(Group, "tx-today", now);

        var initialBuffer = new IOutboxContextOperations<TestMessage>[4];
        int todayRented = await manager.RentDelivery<TestMessage>(
            initialBuffer, TimeSpan.FromSeconds(30), todayFilter, Ct);

        // The normal message is delivered; future tasks exist but are held back by the batching
        // window checked at rent time (msg_created_at <= retry cutoff).
        Assert.Equal(1, todayRented);
        Assert.Equal("normal", initialBuffer[0].Payload.PayloadId);

        Dictionary<string, TaskSnapshot> tasks = await ReadTasksAsync(tables);

        Assert.Equal(3, tasks.Count);
        Assert.Equal(now.ToUnixTimeSeconds(), tasks["normal"].TaskCreatedAt);
        Assert.Equal(futureTen.ToUnixTimeSeconds(), tasks["future-10"].TaskCreatedAt);
        Assert.Equal(futureTwelve.ToUnixTimeSeconds(), tasks["future-12"].TaskCreatedAt);
        Assert.Equal(DeliveryStatusCode.Processing, tasks["normal"].Status);
        Assert.Equal(DeliveryStatusCode.Pending, tasks["future-10"].Status);
        Assert.Equal(DeliveryStatusCode.Pending, tasks["future-12"].Status);

        initialBuffer[0].Ok("done");
        Assert.Equal(1, await manager.ReturnDelivery<TestMessage>(
            initialBuffer.AsMemory(0, 1), todayFilter, Ct));

        var clock = (FixedTimeProvider)provider.GetRequiredService<TimeProvider>();

        // Backlog mirrors rentability: both future tasks are outside the upper batching bound.
        OutboxBacklogEntry beforeDue = Assert.Single(
            await Probe(provider, clock).GetBacklogAsync([Target()], Ct));
        Assert.Equal(0, beforeDue.ReadyCount);

        DateTimeOffset dueTen = futureTen.AddMinutes(1);
        clock.Now = dueTen;

        OutboxBacklogEntry atDue = Assert.Single(
            await Probe(provider, clock).GetBacklogAsync([Target()], Ct));
        Assert.Equal(1, atDue.ReadyCount);

        OutboxMessageFilter tenFilter = TestOutboxHost.Filter(
            Group, "tx-ten", dueTen, lookback: TimeSpan.FromDays(7));
        var tenBuffer = new IOutboxContextOperations<TestMessage>[4];

        int tenRented = await manager.RentDelivery<TestMessage>(
            tenBuffer, TimeSpan.FromSeconds(30), tenFilter, Ct);

        // Task created at futureTen is materialized 10 days after "now" while the lookback is only
        // 7 days. With task_created_at = materialization time it would already be outside the window.
        Assert.Equal(1, tenRented);
        Assert.Equal("future-10", tenBuffer[0].Payload.PayloadId);

        tenBuffer[0].Ok("done");
        Assert.Equal(1, await manager.ReturnDelivery<TestMessage>(
            tenBuffer.AsMemory(0, 1), tenFilter, Ct));

        DateTimeOffset dueTwelve = futureTwelve.AddMinutes(1);
        clock.Now = dueTwelve;
        OutboxMessageFilter twelveFilter = TestOutboxHost.Filter(
            Group, "tx-twelve", dueTwelve, lookback: TimeSpan.FromDays(7));
        var twelveBuffer = new IOutboxContextOperations<TestMessage>[4];

        int twelveRented = await manager.RentDelivery<TestMessage>(
            twelveBuffer, TimeSpan.FromSeconds(30), twelveFilter, Ct);

        Assert.Equal(1, twelveRented);
        Assert.Equal("future-12", twelveBuffer[0].Payload.PayloadId);
    }

    private static OutboxBacklogTarget Target()
        => new(Group, TimeSpan.FromDays(7), TimeSpan.Zero);

    private static PgOutboxBacklogProbe Probe(IServiceProvider provider, FixedTimeProvider clock)
        => new(
            provider.GetRequiredService<IPgDataSource>(),
            provider.GetRequiredKeyedService<SqlOutboxBuilder>(OutboxScope.DefaultKey),
            provider.GetRequiredKeyedService<PgOutboxStorageTablesProbe>(OutboxScope.DefaultKey),
            new FixedTenants(TenantId),
            timeProvider: clock);

    private async Task<Dictionary<string, TaskSnapshot>> ReadTasksAsync(PgOutboxTableSettings tables)
    {
        await using var connection = new NpgsqlConnection(fixture.ConnectionString);
        await connection.OpenAsync(Ct);
        await using var command = new NpgsqlCommand(
            $"""
            SELECT
              {tables.TaskQueue.Fields.MsgPayloadId},
              {tables.TaskQueue.Fields.TaskCreatedAt},
              {tables.TaskQueue.Fields.DeliveryStatusCode}
            FROM {tables.GetQualifiedTaskTableName()}
            """,
            connection);

        Dictionary<string, TaskSnapshot> result = [];
        await using NpgsqlDataReader reader = await command.ExecuteReaderAsync(Ct);

        while (await reader.ReadAsync(Ct))
        {
            result.Add(
                reader.GetString(0),
                new TaskSnapshot(reader.GetInt64(1), (DeliveryStatusCode)reader.GetInt32(2)));
        }

        return result;
    }

    private sealed record TaskSnapshot(long TaskCreatedAt, DeliveryStatusCode Status);

    private sealed class FixedTenants(params int[] tenantIds) : IOutboxPartitionalSupport
    {
        public ValueTask<int[]> GetTenantIdsAsync(CancellationToken cancellationToken) => new(tenantIds);

        public Task<IReadOnlyCollection<OutboxTenantPartPair>> GetMsgParts(CancellationToken cancellationToken)
            => Task.FromResult<IReadOnlyCollection<OutboxTenantPartPair>>([]);

        public Task<IReadOnlyCollection<OutboxTenantPartPair>> GetTaskParts(CancellationToken cancellationToken)
            => Task.FromResult<IReadOnlyCollection<OutboxTenantPartPair>>([]);
    }

    [Theory]
    [InlineData("outbox", null, true)]
    [InlineData("outbox__1__orders", null, true)]
    [InlineData("outbox_other", null, false)]
    [InlineData("outbox", "positive_id", false)]
    public void MissingPartitionUsesStructuredDiagnostics(string table, string? constraint, bool expected)
    {
        var error = new PostgresException("подходящая секция не найдена", "ERROR", "ERROR",
            PostgresErrorCodes.CheckViolation, tableName: table, constraintName: constraint);
        Assert.Equal(expected, OutboxTaskLoader.IsMissingTaskPartition(error, "outbox"));
    }
}
