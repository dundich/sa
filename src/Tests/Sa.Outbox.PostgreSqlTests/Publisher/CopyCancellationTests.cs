using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Sa.Data.PostgreSql.Fixture;
using Sa.Outbox;
using Sa.Outbox.PlugServices;
using Sa.Outbox.PostgreSql.Configuration;
using Sa.Outbox.Serialization;

namespace Sa.Outbox.PostgreSqlTests.Publisher;

public sealed class CopyCancellationTests(CopyCancellationTests.Fixture fixture)
    : IClassFixture<CopyCancellationTests.Fixture>
{
    public sealed class Fixture : PgDataSourceFixture;

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CancelDuringSerialization_StopsBatchAndRollsBack(bool external)
    {
        var token = TestContext.Current.CancellationToken;
        using var source = CancellationTokenSource.CreateLinkedTokenSource(token);
        var serializer = new CancelOnSecondRow(source);
        await using var provider = TestOutboxHost.Build(fixture.ConnectionString,
            external ? "copy_external" : "copy_owned", serializer: serializer);
        var writer = provider.GetRequiredService<IOutboxBulkWriter>();
        var batch = new OutboxMessageBatch<string>(
            new OutboxMessageBatchItem<string>[] { new("1", "first"), new("2", "second"), new("3", "third") },
            new OutboxPartInfo(1, "part", DateTimeOffset.UtcNow));

        await using var connection = new NpgsqlConnection(fixture.ConnectionString);
        await connection.OpenAsync(token);
        await using var transaction = external ? await connection.BeginTransactionAsync(token) : null;
        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => writer.InsertBulk(batch, transaction, source.Token).AsTask());
        Assert.Equal(source.Token, error.CancellationToken);
        Assert.Equal(2, serializer.Calls);
        if (transaction is not null) await transaction.RollbackAsync(token);

        var tables = provider.GetRequiredService<PgOutboxTableSettings>();
        await using var command = new NpgsqlCommand($"SELECT COUNT(*) FROM {tables.GetQualifiedMsgTableName()}", connection);
        Assert.Equal(0L, await command.ExecuteScalarAsync(token));
    }

    private sealed class CancelOnSecondRow(CancellationTokenSource source) : IOutboxMessageSerializer
    {
        public int Calls { get; private set; }

        public T? Deserialize<T>(Stream stream) => throw new NotSupportedException();

        public void Serialize<T>(Stream stream, T value)
        {
            OutboxMessageSerializer.Instance.Serialize(stream, value);
            if (++Calls == 2) source.Cancel();
        }
    }
}
