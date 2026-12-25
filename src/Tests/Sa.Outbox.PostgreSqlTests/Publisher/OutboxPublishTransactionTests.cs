using Npgsql;
using Sa.Data.PostgreSql;
using Sa.Outbox.Exceptions;
using Sa.Outbox.PostgreSql.Configuration;
using Sa.Outbox.PostgreSql.Publication;
using Sa.Outbox.PostgreSql.Services;
using Sa.Outbox.Publication;

namespace Sa.Outbox.PostgreSqlTests.Publisher;

/// <summary>
/// Verifies that published messages can be enlisted in a caller-controlled PostgreSQL transaction
/// (an explicit <c>NpgsqlTransaction</c> or one opened via
/// <see cref="IPgDataSource.BeginTransactionAsync"/>), and that the same-database guard rejects foreign
/// transactions.
/// </summary>
public class OutboxPublishTransactionTests(OutboxPublishTransactionTests.Fixture fixture)
    : IClassFixture<OutboxPublishTransactionTests.Fixture>
{
    public class Fixture : OutboxPostgreSqlFixture<IOutboxMessagePublisher>
    {
    }

    private IOutboxMessagePublisher Publisher => fixture.Sub;

    private IPgDataSource DataSource => fixture.DataSource;

    private CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public void Guard_OnlyHostIsCaseInsensitive()
    {
        var source = new NpgsqlConnectionStringBuilder("Host=Db;Port=5432;Database=Orders");
        Assert.True(PgOutboxDatabaseGuard.Matches(source, "db", 5432, "Orders"));
        Assert.False(PgOutboxDatabaseGuard.Matches(source, "db", 5432, "orders"));
        Assert.False(PgOutboxDatabaseGuard.Matches(source, "db", 5433, "Orders"));
    }

    [Fact]
    public async Task Guard_AcceptsOwnMultiHostTransactionButRejectsAnotherHostList()
    {
        var builder = new NpgsqlConnectionStringBuilder(fixture.ConnectionString);
        string primary = TestValue.Required(builder.Host);
        builder.Host = $"{primary},127.0.0.1:1";
        await using var multi = IPgDataSource.Create(builder.ConnectionString);
        var guard = new PgOutboxDatabaseGuard(multi);
        await using var conn = await multi.OpenDbConnectionAsync(Ct);
        await using var tx = await conn.BeginTransactionAsync(Ct);
        guard.EnsureSameDatabase(tx);

        builder.Host = $"{primary},127.0.0.1:2";
        await using var foreign = IPgDataSource.Create(builder.ConnectionString);
        var other = new PgOutboxDatabaseGuard(foreign);
        Assert.Throws<InvalidOperationException>(() => other.EnsureSameDatabase(tx));
    }

    [Fact]
    public async Task Publish_ExplicitTransaction_Commit_MakesRowsVisible()
    {
        await using NpgsqlConnection conn = await DataSource.OpenDbConnectionAsync(Ct);
        await using NpgsqlTransaction tx = await conn.BeginTransactionAsync(Ct);

        ulong result = await Publisher.PublishBatchAsync([Msg(101)], tenantId: 101, PgOutboxPublishOptions.InTransaction(tx), Ct);

        Assert.Equal(1UL, result);

        await tx.CommitAsync(Ct);

        Assert.Equal(1, await Count(101));
    }

    [Fact]
    public async Task Publish_ExplicitTransaction_Rollback_LeavesNoRows()
    {
        await using NpgsqlConnection conn = await DataSource.OpenDbConnectionAsync(Ct);
        await using NpgsqlTransaction tx = await conn.BeginTransactionAsync(Ct);

        await Publisher.PublishBatchAsync([Msg(102)], tenantId: 102, PgOutboxPublishOptions.InTransaction(tx), Ct);

        await tx.RollbackAsync(Ct);

        Assert.Equal(0, await Count(102));
    }

    [Fact]
    public async Task Publish_DataSourceBeginTransaction_Commit_MakesRowsVisible()
    {
        await using PgTransaction sqlTx = await DataSource.BeginTransactionAsync(Ct);

        await Publisher.PublishBatchAsync([Msg(108)], tenantId: 108, PgOutboxPublishOptions.InTransaction(sqlTx.Transaction), Ct);

        await sqlTx.CommitAsync(Ct);

        Assert.Equal(1, await Count(108));
    }

    [Fact]
    public async Task Publish_DataSourceBeginTransaction_DisposeWithoutCommit_RollsBack()
    {
        await using (PgTransaction sqlTx = await DataSource.BeginTransactionAsync(Ct))
        {
            await Publisher.PublishBatchAsync([Msg(109)], tenantId: 109, PgOutboxPublishOptions.InTransaction(sqlTx.Transaction), Ct);
        }

        Assert.Equal(0, await Count(109));
    }

    [Fact]
    public async Task Publish_TransactionFromDifferentDatabase_Throws()
    {
        const string otherDb = "sa_outbox_other";

        await DataSource.ExecuteNonQueryAsync($"CREATE DATABASE {otherDb}", Ct);

        var builder = new NpgsqlConnectionStringBuilder(fixture.ConnectionString)
        {
            Database = otherDb,
        };

        await using NpgsqlConnection conn = await NpgsqlDataSource.Create(builder.ConnectionString).OpenConnectionAsync(Ct);
        await using NpgsqlTransaction tx = await conn.BeginTransactionAsync(Ct);

        OutboxPublishException ex = await Assert.ThrowsAsync<OutboxPublishException>(
            () => Publisher.PublishBatchAsync([Msg(110)], tenantId: 110, PgOutboxPublishOptions.InTransaction(tx), Ct).AsTask());

        InvalidOperationException inner = Assert.IsType<InvalidOperationException>(ex.InnerException);
        Assert.Contains("different database", inner.Message, StringComparison.Ordinal);

        // The failed chunk is still reported, so the caller can retry it against the right database.
        Assert.NotEqual(Guid.Empty, Assert.Single(ex.Items).TraceId);
    }

    [Fact]
    public async Task PublishInTransaction_DataSourceTransaction_Commit_MakesRowsVisible()
    {
        await using PgTransaction sqlTx = await DataSource.BeginTransactionAsync(Ct);

        ulong result = await Publisher.PublishBatchAsync([Msg(111)], tenantId: 111, PgOutboxPublishOptions.InTransaction(sqlTx.Transaction), Ct);

        Assert.Equal(1UL, result);

        await sqlTx.CommitAsync(Ct);

        Assert.Equal(1, await Count(111));
    }

    [Fact]
    public async Task PublishInTransaction_NpgsqlTransaction_Rollback_LeavesNoRows()
    {
        await using NpgsqlConnection conn = await DataSource.OpenDbConnectionAsync(Ct);
        await using NpgsqlTransaction tx = await conn.BeginTransactionAsync(Ct);

        await Publisher.PublishBatchAsync([Msg(112)], tenantId: 112, PgOutboxPublishOptions.InTransaction(tx), Ct);

        await tx.RollbackAsync(Ct);

        Assert.Equal(0, await Count(112));
    }

    [Fact]
    public async Task PublishSingleInTransaction_DataSourceTransaction_Commit_MakesTheRowVisible()
    {
        await using PgTransaction sqlTx = await DataSource.BeginTransactionAsync(Ct);

        Guid trace = Guid.CreateVersion7();
        ulong result = await Publisher.PublishAsync(
            Msg(113), tenantId: 113, PgOutboxPublishOptions.InTransaction(sqlTx.Transaction, trace), Ct);

        Assert.Equal(1UL, result);

        await sqlTx.CommitAsync(Ct);

        Assert.Equal(1, await Count(113));
        string sql = $"SELECT {OutboxFieldDefaults.MsgTraceId} FROM {PgOutboxTableSettings.Defaults.DatabaseTableName}{PgOutboxTableSettings.MessageTable.Suffix} WHERE {OutboxFieldDefaults.TenantId} = 113";
        Assert.Equal(trace, await DataSource.ExecuteReaderFirstAsync<Guid>(sql, [], Ct));
    }

    private static TestMessage Msg(int tenantId) => new()
    {
        PayloadId = $"p-{tenantId}",
        Content = $"content-{tenantId}",
        TenantId = tenantId,
    };

    private async Task<int> Count(int tenantId)
    {
        string sql = $"""
            SELECT count(*) FROM
              {PgOutboxTableSettings.Defaults.DatabaseTableName}{PgOutboxTableSettings.MessageTable.Suffix}
            WHERE {OutboxFieldDefaults.TenantId} = @t
            """;

        return await DataSource.ExecuteReaderFirstAsync<int>(
            sql,
            [new NpgsqlParameter("t", tenantId)],
            Ct);
    }
}
