using Microsoft.Extensions.DependencyInjection;
using Sa.Data.PostgreSql;
using Sa.Data.PostgreSql.Fixture;
using Sa.Outbox.Delivery;
using Sa.Outbox.PostgreSql;
using Sa.Outbox.PostgreSql.Configuration;
using Sa.Partitional.PostgreSql;

namespace Sa.Outbox.PostgreSqlTests.Configuration;

public sealed class PartitionFillFactorTests(PgDataSourceFixture fixture) : IClassFixture<PgDataSourceFixture>
{
    [Theory]
    [InlineData(null, null, 40)]
    [InlineData(65, null, 65)]
    [InlineData(65, 50, 50)]
    public async Task Migration_AppliesTaskFillFactorOnlyToTaskLeaves(int? table, int? partition, int expected)
    {
        var token = TestContext.Current.CancellationToken;
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSaOutboxUsingPostgreSql(pg => pg
            .WithDataSource(ds => ds.Options(o => o.Configure(s => s.ConnectionString = fixture.ConnectionString)))
            .WithSchema($"fillfactor_{expected}")
            .WithOutboxSettings((_, settings) =>
            {
                if (table.HasValue) settings.TableSettings.TaskQueue.FillFactor = table.Value;
            })
            .WithPartitions(p =>
            {
                if (partition.HasValue) p.TaskQueue.WithFillFactor(partition.Value);
            }),
            b => b.WithTenants((_, tenants) => tenants.WithTenantIds(1))
                .WithMetadata((_, types) => types.AddMetadata<TestMessage>("events", m => m.PayloadId))
                .WithDeliveries(d => d.AddReader<TestMessage>("pull")));
        await using var provider = services.BuildServiceProvider();
        var migration = provider.GetRequiredKeyedService<IPartitionMigrationService>(OutboxScope.DefaultKey);
        var result = await migration.MigrateAsync([DateTimeOffset.UtcNow], token);
        Assert.Equal(PartitionMigrationStatus.Completed, result.Status);

        var tables = provider.GetRequiredService<PgOutboxTableSettings>();
        await AssertLeavesAsync(tables.GetQualifiedTaskTableName(), expected);
        await AssertLeavesAsync(tables.GetQualifiedMsgTableName(), 100);
        await AssertLeavesAsync(tables.GetQualifiedDeliveryTableName(), 100);
        await AssertLeavesAsync(tables.GetQualifiedErrorTableName(), 100);

        async Task AssertLeavesAsync(string root, int fillFactor)
        {
            string sql = $"""
                SELECT c.reloptions
                FROM pg_partition_tree('{root}'::regclass) t
                JOIN pg_class c ON c.oid = t.relid
                WHERE t.isleaf
                """;
            var leaves = await fixture.DataSource.ExecuteReaderListAsync(sql, r => r.GetFieldValue<string[]>(0), token);
            Assert.NotEmpty(leaves);
            Assert.All(leaves, options => Assert.Contains($"fillfactor={fillFactor}", options));
        }
    }
}
