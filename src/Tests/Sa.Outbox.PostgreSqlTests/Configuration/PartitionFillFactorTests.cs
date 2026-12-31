using Microsoft.Extensions.DependencyInjection;
using Sa.Data.PostgreSql;
using Sa.Data.PostgreSql.Fixture;
using Sa.Outbox.Delivery;
using Sa.Outbox.PostgreSql;
using Sa.Outbox.PostgreSql.Configuration;
using Sa.Outbox.PostgreSql.Tracking;
using Sa.Partitional.PostgreSql;

namespace Sa.Outbox.PostgreSqlTests.Configuration;

public sealed class PartitionFillFactorTests(PgDataSourceFixture fixture) : IClassFixture<PgDataSourceFixture>
{
    [Theory]
    [InlineData(null)]
    [InlineData(45)]
    public async Task Migration_AppliesLostFillFactorOnlyWhenConfigured(int? fillFactor)
    {
        var token = TestContext.Current.CancellationToken;
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSaOutboxUsingPostgreSql(pg => pg.WithConnectionString(fixture.ConnectionString)
            .WithSchema(fillFactor.HasValue ? "lost_custom" : "lost_default")
            .WithPartitions(p =>
            {
                p.Message.TrackLosses();
                if (fillFactor.HasValue) p.Lost.WithFillFactor(fillFactor.Value);
            }));
        await using var provider = services.BuildServiceProvider();
        var migration = provider.GetRequiredKeyedService<IPartitionMigrationService>(OutboxScope.DefaultKey);
        var result = await migration.MigrateAsync([DateTimeOffset.UtcNow], token);
        Assert.Equal(PartitionMigrationStatus.Completed, result.Status);

        var settings = provider.GetRequiredService<PgOutboxSettings>();
        await AssertLeavesAsync(OutboxLossReader.Name(settings), fillFactor, token);
    }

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
        await AssertLeavesAsync(tables.GetQualifiedTaskTableName(), expected, token);
        await AssertLeavesAsync(tables.GetQualifiedMsgTableName(), 100, token);
        await AssertLeavesAsync(tables.GetQualifiedDeliveryTableName(), 100, token);
        await AssertLeavesAsync(tables.GetQualifiedErrorTableName(), 100, token);
    }

    private async Task AssertLeavesAsync(string root, int? fillFactor, CancellationToken token)
    {
        string sql = $"""
            SELECT COALESCE(c.reloptions, ARRAY[]::text[])
            FROM pg_partition_tree('{root}'::regclass) t
            JOIN pg_class c ON c.oid = t.relid
            WHERE t.isleaf
            """;
        var leaves = await fixture.DataSource.ExecuteReaderListAsync(sql, r => r.GetFieldValue<string[]>(0), token);
        Assert.NotEmpty(leaves);
        foreach (var options in leaves)
        {
            if (fillFactor.HasValue) Assert.Contains($"fillfactor={fillFactor}", options);
            else Assert.DoesNotContain(options, option => option.StartsWith("fillfactor=", StringComparison.Ordinal));
        }
    }
}
