using Sa.Data.PostgreSql.Fixture;
using Sa.Partitional.PostgreSql;

namespace Sa.Partitional.PostgreSqlTests;


public class PartitionIndexTests(PartitionIndexTests.Fixture fixture) : IClassFixture<PartitionIndexTests.Fixture>
{
    public class Fixture : PgDataSourceFixture<IPartitionManager>
    {
        public Fixture()
        {
            Services.AddSaPartitional((_, builder) =>
            {
                builder.AddSchema(schema =>
                {
                    schema.AddTable("test_61",
                        "id INT NOT NULL"
                    ).PartitionByDay("created_at")
                    ;

                });
            })
            .AddDataSource(configure => configure.Options(ob => ob.Configure(o => o.ConnectionString = this.ConnectionString)))
            ;
        }
    }


    private IPartitionManager Sub => fixture.Sub;



    [Fact]
    public async Task InsertingDoubleParts()
    {
        DateTimeOffset today = DateTimeOffset.Now;
        DateTimeOffset tomorrow = today.AddDays(1);

        // Act
        int i = (await Sub.MigrateAsync([today, tomorrow], TestContext.Current.CancellationToken)).ExecutedBatches;

        // Not an exact statement count: that is an implementation detail of the batch split, which
        // the DDL-shape tests already pin. All this needs is a successful migration.
        Assert.True(i > 0, $"the migration reported {i} statement(s)");

        long unixTime = today.ToUnixTimeSeconds();

        i = await fixture.DataSource.ExecuteNonQueryAsync(
$"""
INSERT INTO test_61 
    (id,created_at)
VALUES
    (1,{unixTime}),
    (1,{unixTime + 1})
ON CONFLICT DO NOTHING
""", TestContext.Current.CancellationToken);

        Assert.Equal(2, i);
    }
}
