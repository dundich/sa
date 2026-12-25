using Npgsql;
using Sa.Data.PostgreSql;
using Sa.Outbox.PostgreSql.Commands;
using Sa.Outbox.PostgreSql.Configuration;
using Sa.Outbox.PostgreSql.Publication;
using Sa.Outbox.Publication;

namespace Sa.Outbox.PostgreSqlTests.Publisher;

public sealed class PgDetailedPublishTests(PgDetailedPublishTests.Fixture fixture)
    : IClassFixture<PgDetailedPublishTests.Fixture>
{
    public sealed class Fixture : OutboxPostgreSqlFixture<IOutboxMessagePublisher>;

    private static CancellationToken TestToken => TestContext.Current.CancellationToken;

    [Fact]
    public async Task AcceptedInCallerTransactionStillRequiresCommit()
    {
        var input = new TestMessage { PayloadId = "repeat", TenantId = 501 };
        var trace = Guid.NewGuid();
        await using var connection = await fixture.DataSource.OpenDbConnectionAsync(TestToken);
        await using var transaction = await connection.BeginTransactionAsync(TestToken);
        var results = await fixture.Sub.PublishBatchDetailedAsync(new[] { input, input }, 501,
            PgOutboxPublishOptions.InTransaction(transaction, trace), TestToken);
        Assert.Equal(2, results.Length);
        Assert.All(results, row =>
        {
            Assert.Same(input, row.Input);
            Assert.Equal(trace, row.TraceId);
            Assert.Equal(OutboxPublishStatus.Accepted, row.Status);
        });
        await transaction.RollbackAsync(TestToken);
        Assert.Equal(0, await CountAsync());
        var committed = await fixture.Sub.PublishBatchDetailedAsync(new[] { input }, 501, TestToken);
        Assert.Equal(OutboxPublishStatus.Accepted, Assert.Single(committed).Status);
        Assert.Equal(1, await CountAsync());
    }

    private async Task<int> CountAsync()
    {
        string sql = $"SELECT count(*) FROM {PgOutboxTableSettings.Defaults.DatabaseTableName}{PgOutboxTableSettings.MessageTable.Suffix} WHERE {OutboxFieldDefaults.TenantId} = 501";
        return await fixture.DataSource.ExecuteReaderFirstAsync<int>(sql, [], TestToken);
    }

    [Fact]
    public void LostCommitReplyIsUnknownAndCannotBeRetried()
    {
        var error = new NpgsqlException("connection lost", new IOException());
        var progress = new PgWriteProgress { CopyStarted = true };
        Assert.True(progress.CanRetry(error, 0));
        Assert.Equal(OutboxRejectionReason.StorageRejected, progress.Failure(1, error)[0].Reason);
        progress.AwaitingConfirmation = true;
        Assert.False(progress.CanRetry(error, 0));
        Assert.All(progress.Failure(2, error), item =>
        {
            Assert.Equal(OutboxPublishStatus.Unknown, item.Status);
            Assert.Same(error, item.Error);
        });
        progress.ConfirmedCount = 1;
        Assert.Equal(OutboxPublishStatus.Accepted, progress.Failure(1, error)[0].Status);
    }

    [Fact]
    public void SerializationFailureDistinguishesRollbackFromUnattemptedRows()
    {
        var progress = new PgWriteProgress { CopyStarted = true, SerializationIndex = 1 };
        var rows = progress.Failure(3, new FormatException());
        Assert.Equal(OutboxRejectionReason.StorageRejected, rows[0].Reason);
        Assert.Equal(OutboxRejectionReason.InvalidInput, rows[1].Reason);
        Assert.Equal(OutboxRejectionReason.NotAttempted, rows[2].Reason);
    }
}
