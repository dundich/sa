using Microsoft.Extensions.DependencyInjection;
using Sa.Data.PostgreSql;
using Sa.Data.PostgreSql.Fixture;
using Sa.Outbox.Delivery;
using Sa.Outbox.PostgreSql;
using Sa.Outbox.PostgreSql.Configuration;
using Sa.Outbox.Publication;

namespace Sa.Outbox.PostgreSqlTests.Delivery;

public sealed class ManualReaderTests(PgDataSourceFixture fixture) : IClassFixture<PgDataSourceFixture>
{
    [Fact]
    public async Task ManualGroup_PublishesRentsAndConfirmsWithoutScheduler()
    {
        var token = TestContext.Current.CancellationToken;
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSaOutboxUsingPostgreSql(pg =>
        {
            pg.WithDataSource(b => b.Options(o => o.Configure(s => s.ConnectionString = fixture.ConnectionString)));
            pg.WithMessageSerializer(_ => OutboxMessageSerializer.Instance);
            pg.WithOutboxSettings((_, s) =>
            {
                s.MigrationSettings.AsBackgroundJob = false;
                s.CleanupSettings.AsBackgroundJob = false;
            });
        }, b => b.WithTenants((_, tenants) => tenants.WithTenantIds(1))
            .WithMetadata((_, types) => types.AddMetadata<TestMessage>("orders", m => m.PayloadId))
            .WithDeliveries(d => d.AddReader<TestMessage>("manual")));
        await using var provider = services.BuildServiceProvider();
        var reader = provider.GetRequiredService<IOutboxReader<TestMessage>>();
        var publisher = provider.GetRequiredService<IOutboxMessagePublisher>();
        await using var initial = await reader.ReadAsync(1, 2, token);
        Assert.True(initial.Messages.IsEmpty);

        TestMessage[] messages = [new() { PayloadId = "one", TenantId = 1 }, new() { PayloadId = "two", TenantId = 1 }];
        Assert.Equal(2UL, await publisher.PublishBatchAsync(messages, m => m.TenantId, token));
        await using var batch = await reader.ReadAsync(1, 2, token);
        Assert.Equal(2, batch.Messages.Length);
        Assert.Equal("one", batch.Messages.Span[0].Payload.PayloadId);
        await batch.AckAsync(token);
        var tables = provider.GetRequiredService<PgOutboxTableSettings>();
        string sql = $"SELECT count(*) FROM {tables.GetQualifiedTaskTableName()} WHERE delivery_status_code=200";
        Assert.Equal(2L, await fixture.DataSource.ExecuteReaderFirstAsync<long>(sql, token));
        await using var next = await reader.ReadAsync(1, 2, token);
        Assert.True(next.Messages.IsEmpty);
    }
}
