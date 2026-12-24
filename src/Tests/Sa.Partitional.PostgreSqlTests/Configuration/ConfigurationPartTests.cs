using Sa.Fixture;
using Sa.Partitional.PostgreSql;

namespace Sa.Partitional.PostgreSqlTests.Configuration;


public class ConfigurationPartTests(ConfigurationPartTests.Fixture fixture)
    : IClassFixture<ConfigurationPartTests.Fixture>
{
    public class Fixture : SaFixture<IPartitionSettingsBuilder>
    {
        public Fixture()
        {
            Services.AddSaPartitional((_, builder) => builder.AddSchema(schema =>
            {

                schema
                    .AddTable("test_1",
                        "part TEXT NOT NULL",
                        "lock_instance_id TEXT NOT NULL",
                        "lock_expires_on bigint NOT NULL",
                        "payload_id TEXT NOT NULL"
                    )
                    .PartitionByList("part", "lock_instance_id").ThenByRange("date", PgPartBy.Day)
                    ;

                schema
                    .AddTable("test_2",
                        "name TEXT NOT NULL"
                    )
                    .PartitionByList("name").ThenByRange("created_at", PgPartBy.Day)
                    ;

            }))
            .WithTables((_, builder) => builder.AddSchema(schema =>
            {
                schema
                    .AddTable("test_3",
                        "text TEXT NOT NULL"
                    ).PartitionByDay("created_at")
                ;
            }));
        }
    }

    [Fact]
    public void PartitionalPostgreSql_SettingsBuiling()
    {
        IPartitionSettingsBuilder builder = fixture.Sub;
        ITableSettingsStorage settings = builder.Build();
        Assert.Equal(3, settings.Tables.Count);
    }

    [Fact]
    public void PartitionalPostgreSql_CheckIdName_Test()
    {
        IPartitionSettingsBuilder builder = fixture.Sub;
        ITableSettingsStorage storage = builder.Build();
        ITableSettings? settings = storage.Tables.FirstOrDefault(c => c.FullName == "public.test_1");
        Assert.NotNull(settings);
        Assert.NotNull(builder);
        Assert.Equal("part", settings.IdFieldName);
    }
}
