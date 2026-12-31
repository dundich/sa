using Microsoft.Extensions.DependencyInjection;
using Sa.Data.PostgreSql;
using Sa.Outbox.PostgreSql.Configuration;
using Sa.Outbox.PostgreSql.SqlBuilder;
using Sa.Outbox.Publication;

namespace Sa.Outbox.PostgreSqlTests.Commands;

/// <summary>Checks runtime pruning and tenant visibility on real PostgreSQL partitions.</summary>
public class SqlSelectTenantPlanTests(SqlSelectTenantPlanTests.Fixture fixture)
    : IClassFixture<SqlSelectTenantPlanTests.Fixture>
{
    private const int MessagesPerTenant = 200;
    private const int TenantCount = 4;
    private const int TotalMessages = MessagesPerTenant * TenantCount;

    public class Fixture : OutboxPostgreSqlFixture<IOutboxMessagePublisher>
    {
        public Fixture() : base()
        {
            Services.AddSaOutbox(builder => builder
                .WithMetadata((_, b) => b.AddMetadata<TestMessage>("root_1", m => m.PayloadId))
                .WithTenants((_, s) => s.WithTenantIds(1, 2, 3, 4))
            );
        }
    }

    private IPgDataSource DataSource => fixture.DataSource;

    private SqlOutboxBuilder Builder =>
        fixture.ServiceProvider.GetRequiredKeyedService<SqlOutboxBuilder>(Sa.Outbox.OutboxScope.DefaultKey);

    private PgOutboxTableSettings TableSettings =>
        fixture.ServiceProvider.GetRequiredService<PgOutboxTableSettings>();


    [Fact]
    public async Task SelectTenant_PlansWithoutSortingTheMessageTable()
    {
        var ct = TestContext.Current.CancellationToken;

        List<TestMessage> messages = [];
        for (var tenant = 1; tenant <= TenantCount; tenant++)
        {
            for (var i = 0; i < MessagesPerTenant; i++)
            {
                messages.Add(new TestMessage
                {
                    PayloadId = $"p-{tenant}-{i:D4}",
                    Content = $"payload for tenant {tenant} #{i}",
                    TenantId = tenant,
                });
            }
        }

        var published = await fixture.Sub.PublishBatchAsync(messages, m => m.TenantId, ct);
        Assert.Equal((ulong)TotalMessages, published);

        // The message table is partitioned per tenant, and every message is still unprocessed,
        // so the table holds the full seeded volume and the plan is taken against it.
        var plan = await ExplainAsync(Builder.SqlSelectTenant, ct);
        foreach (var line in plan) Console.WriteLine(line);

        Assert.DoesNotContain(plan, line => line.Contains("WindowAgg", StringComparison.Ordinal));
        Assert.Contains(plan, line => line.Contains("Limit", StringComparison.Ordinal)
            && line.Contains("actual", StringComparison.Ordinal));
        var scans = plan.Where(line => line.Contains("Scan on ", StringComparison.Ordinal)
            && line.Contains(TableSettings.Message.TableName, StringComparison.Ordinal)
            && line.Contains("actual", StringComparison.Ordinal)).ToArray();
        Assert.NotEmpty(scans);
        Assert.All(scans, line => Assert.Matches(@"[(]actual[^)]*rows=[01] loops=", line));
    }

    [Fact]
    public async Task DiscoverySkipsEmptyPartitionsAndFallsBackForDefault()
    {
        var ct = TestContext.Current.CancellationToken;
        var settings = new PgOutboxTableSettings { DatabaseSchemaName = "discovery" };
        var sql = new SqlOutboxBuilder(settings);
        var table = settings.GetQualifiedMsgTableName();
        var tenant = settings.Message.Fields.TenantId;
        await DataSource.ExecuteNonQueryAsync($"""
            CREATE SCHEMA discovery;
            CREATE TABLE {table} ({tenant} int NOT NULL) PARTITION BY LIST ({tenant});
            CREATE TABLE discovery.empty_child PARTITION OF {table} FOR VALUES IN (2);
            CREATE TABLE discovery.active_child PARTITION OF {table} FOR VALUES IN (3);
            INSERT INTO {table} VALUES (3), (3);
            """, ct);
        Assert.Equal(3, Assert.Single(await DataSource.ExecuteReaderListAsync(sql.SqlSelectTenant, r => r.GetInt32(0), ct)));
        await DataSource.ExecuteNonQueryAsync($"""
            CREATE TABLE discovery.other PARTITION OF {table} DEFAULT;
            INSERT INTO {table} VALUES (8), (9), (8);
            """, ct);
        foreach (var query in new[] { sql.SqlSelectTenant, sql.SqlSelectTenantForMetrics })
        {
            var result = await DataSource.ExecuteReaderListAsync(query, r => r.GetInt32(0), ct);
            Assert.Equal(new[] { 3, 8, 9 }, result.Order());
        }
    }

    [Fact]
    public async Task SelectTenant_ReturnsEveryTenantExactlyOnce()
    {
        // The behavioural half of the change: DISTINCT must still yield the full tenant set.
        // A projection mistake here would return fewer tenants than exist and only show up
        // as a quietly under-consumed outbox.
        //
        // Every configured tenant is seeded *by this test*: both tests in this class share the
        // fixture and therefore the message table, but xUnit gives no order guarantee, and
        // relying on the sibling's seeding made the expected count depend on it. On a CI runner
        // this test ran first, so the table held only the two tenants it had published itself
        // and the assertion went 4 != 2. Two messages per tenant keep the dedup exercised.
        var ct = TestContext.Current.CancellationToken;

        List<TestMessage> messages = [];
        for (var tenant = 1; tenant <= TenantCount; tenant++)
        {
            messages.Add(new TestMessage { PayloadId = $"distinct-{tenant}-a", Content = "a", TenantId = tenant });
            messages.Add(new TestMessage { PayloadId = $"distinct-{tenant}-b", Content = "b", TenantId = tenant });
        }

        var published = await fixture.Sub.PublishBatchAsync(messages, m => m.TenantId, ct);
        Assert.Equal((ulong)messages.Count, published);

        var tenants = await DataSource.ExecuteReaderListAsync(
            Builder.SqlSelectTenant,
            r => r.GetInt32(0),
            ct);

        Assert.Equal(TenantCount, tenants.Count);
        Assert.Equal(tenants.Count, tenants.Distinct().Count());
        Assert.Equal(Enumerable.Range(1, TenantCount), tenants.Order());
    }

    private async Task<List<string>> ExplainAsync(string sql, CancellationToken cancellationToken)
    {
        var rows = await DataSource.ExecuteReaderListAsync(
            $"EXPLAIN (ANALYZE, BUFFERS) {ExecutableSql(sql).TrimEnd(';')}",
            r => r.GetString(0),
            cancellationToken);

        return rows;
    }

    /// <summary>
    /// Strips SQL line comments, which the templates carry and which EXPLAIN cannot parse.
    /// </summary>
    private static string ExecutableSql(string sql)
        => string.Join('\n', sql
            .Split('\n')
            .Select(line => line.Contains("--", StringComparison.Ordinal)
                ? line[..line.IndexOf("--", StringComparison.Ordinal)]
                : line));
}
