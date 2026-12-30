using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Sa.Data.PostgreSql.Fixture;
using Sa.Outbox.PlugServices;
using Sa.Outbox.PostgreSql.Configuration;
using Sa.Outbox.Serialization;
using System.Text.Json;

namespace Sa.Outbox.PostgreSqlTests.Publisher;

public sealed class CopyPayloadTests(PgDataSourceFixture fixture) : IClassFixture<PgDataSourceFixture>
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MixedSizes_CopyOnlyWrittenBytesAcrossBufferGrowth(bool external)
    {
        var token = TestContext.Current.CancellationToken;
        await using var provider = TestOutboxHost.Build(fixture.ConnectionString,
            external ? "payload_external" : "payload_owned", serializer: JsonOutboxMessageSerializer.Instance);
        var writer = provider.GetRequiredService<IOutboxBulkWriter>();
        // JSON string quotes add two bytes. Cross the initial 4 KiB boundary, then grow again.
        OutboxMessageBatchItem<string>[] items =
        [
            new("typical", new string('a', 1534)),
            new("exact", new string('b', 4094)),
            new("larger", new string('c', 4095)),
            new("short", "тест"),
            new("large", new string('d', 1024 * 1024 + 17)),
            new("empty", string.Empty),
            new("last", new string('e', 1534)),
        ];
        var batch = new OutboxMessageBatch<string>(items, new OutboxWriteTarget(1, "part"));
        await using var connection = new NpgsqlConnection(fixture.ConnectionString);
        await connection.OpenAsync(token);
        await using var transaction = external ? await connection.BeginTransactionAsync(token) : null;
        Assert.Equal((ulong)items.Length, await writer.InsertBulk(batch, transaction, token));
        if (transaction is not null) await transaction.CommitAsync(token);

        var tables = provider.GetRequiredService<PgOutboxTableSettings>();
        await using var command = new NpgsqlCommand($"""
            SELECT msg_payload_id, msg_payload_size, msg_payload
            FROM {tables.GetQualifiedMsgTableName()} ORDER BY msg_seq
            """, connection);
        await using var reader = await command.ExecuteReaderAsync(token);
        foreach (var item in items)
        {
            Assert.True(await reader.ReadAsync(token));
            var expected = JsonSerializer.SerializeToUtf8Bytes(item.Payload);
            Assert.Equal(item.PayloadId, reader.GetString(0));
            Assert.Equal(expected.Length, reader.GetInt32(1));
            Assert.Equal(expected, reader.GetFieldValue<byte[]>(2));
        }
        Assert.False(await reader.ReadAsync(token));
    }
}
