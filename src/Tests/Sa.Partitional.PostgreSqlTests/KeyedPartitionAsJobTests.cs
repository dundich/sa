using Microsoft.Extensions.DependencyInjection;
using Sa.Data.PostgreSql;
using Sa.Data.PostgreSql.Fixture;
using Sa.Partitional.PostgreSql;
using Sa.Schedule;

namespace Sa.Partitional.PostgreSqlTests;

/// <summary>
/// End-to-end check that a keyed module's background jobs actually run: the module uses the shared
/// default data source (it configures none of its own), starts its own named schedule, and the
/// migration job creates the list partitions.
/// </summary>
public class KeyedPartitionAsJobTests(KeyedPartitionAsJobTests.Fixture fixture)
    : IClassFixture<KeyedPartitionAsJobTests.Fixture>
{
    const string ModuleKey = "kp";

    public sealed class Fixture : PgDataSourceFixture<IPgDataSource>
    {
        public Fixture()
        {
            // A single shared data source: the keyed module below configures none of its own and
            // therefore resolves this default one.
            Services.AddSaPostgreSqlDataSource(
                ds => ds.Options(ob => ob.Configure(o => o.ConnectionString = this.ConnectionString)));

            Services.AddSaPartitional(ModuleKey, (_, builder) =>
            {
                builder.AddSchema(schema => schema.AddTable("keyed_customer",
                        "id bigint NOT NULL",
                        "country TEXT NOT NULL",
                        "city TEXT NOT NULL")
                    .WithPartSeparator("_")
                    .PartitionByList("country", "city").ThenByRange("created_at", PgPartBy.Day)
                    .WithChildren("RU", "Moscow", "Samara")
                    .WithChildren("USA", "Alabama", "New York"));
            }, asBackgroundJob: true);
        }
    }

    static DateTimeOffset StartOfDay(DateTimeOffset dateTime)
        => new(dateTime.Year, dateTime.Month, dateTime.Day, 0, 0, 0, 0, dateTime.Offset);

    [Fact]
    public async Task KeyedModule_UsesDefaultDataSource_AndItsMigrationJobRuns()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;

        IScheduler scheduler = fixture.ServiceProvider.GetRequiredKeyedService<IScheduler>(ModuleKey);

        int started = await scheduler.StartAsync(ct);
        Assert.True(started > 0);

        IPartRepository repository = fixture.ServiceProvider.GetRequiredKeyedService<IPartRepository>(ModuleKey);

        // Wait for the job's effect instead of sleeping for a hard-coded 800 ms: the keyed module's
        // scheduler runs on its own thread and must be observed, not assumed.
        await AwaitHelper.UntilTrueAsync(
            async () => (await repository.GetPartsFromDateAsync("keyed_customer", StartOfDay(DateTimeOffset.Now), ct)).Count > 0,
            TimeSpan.FromSeconds(30),
            ct);
    }
}
