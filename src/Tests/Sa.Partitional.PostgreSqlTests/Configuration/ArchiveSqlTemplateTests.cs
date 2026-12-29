using Microsoft.Extensions.DependencyInjection;
using Sa.Fixture;
using Sa.Partitional.PostgreSql;
using Sa.Partitional.PostgreSql.SqlBuilder;

namespace Sa.Partitional.PostgreSqlTests.Configuration;

/// <summary>
/// The archive executor batches ordinary detach and schema moves in one transaction.
/// </summary>
public class ArchiveSqlTemplateTests(ArchiveSqlTemplateTests.Fixture fixture) : IClassFixture<ArchiveSqlTemplateTests.Fixture>
{
    private static readonly DateTimeOffset FixedDate = new(2026, 9, 26, 0, 0, 0, TimeSpan.Zero);

    public class Fixture : SaFixture
    {
        public Fixture()
        {
            Services.AddSaPartitional((_, builder) =>
            {
                builder.AddSchema(schema =>
                {
                    schema.AddTable("events",
                        "id INT NOT NULL",
                        "city TEXT NOT NULL"
                    )
                    .PartitionByList("city").ThenByRange("date", PgPartBy.Day)
                    ;
                });
            });
        }

        internal ISqlBuilder SqlBuilder => ServiceProvider.GetRequiredService<ISqlBuilder>();
    }

    private ITableSettings Settings
    {
        get
        {
            ISqlTableBuilder builder = TestValue.Required(fixture.SqlBuilder["public.events"]);
            return builder.Settings;
        }
    }

    private static StrOrNum[] Moscow => ["Moscow"];

    [Fact]
    public void Create_StampsOwnership()
    {
        ISqlTableBuilder builder = TestValue.Required(fixture.SqlBuilder["public.events"]);

        string sql = builder.CreateSql(FixedDate, "Moscow");

        Assert.Contains("COMMENT ON TABLE", sql);
    }

    [Fact]
    public void EnsureArchiveSql_CreatesSchema_Idempotently()
    {
        string sql = Settings.EnsureArchiveSql("archive");

        Assert.Contains("CREATE SCHEMA IF NOT EXISTS \"archive\";", sql);
        Assert.DoesNotContain("ALTER TABLE", sql);
    }

    [Fact]
    public void EnsureArchiveSql_EscapesSchemaName()
    {
        string sql = Settings.EnsureArchiveSql("we\"ird");

        Assert.Contains("CREATE SCHEMA IF NOT EXISTS \"we\"\"ird\";", sql);
        Assert.DoesNotContain("\"we\"ird\"", sql);
    }

    [Fact]
    public void DetachPartSql_IsTransactional_OnTheParent()
    {
        string sql = Settings.DetachPartSql(Moscow, "\"public\".\"events__Moscow__y2026m09d26\"");

        Assert.Equal(
            "ALTER TABLE \"public\".\"events__Moscow\" DETACH PARTITION \"public\".\"events__Moscow__y2026m09d26\";\n",
            sql);
    }

    [Fact]
    public void DetachPartSql_OnRangeOnlyTable_UsesTheRootAsParent()
    {
        // The parent is the immediate one: for a range-only table there is no list level, so the
        // parent is the root itself and the values are empty.
        ITableSettings settings = Settings;
        string sql = settings.DetachPartSql([], "\"public\".\"events__y2026m09d26\"");

        Assert.Equal(
            "ALTER TABLE \"public\".\"events\" DETACH PARTITION \"public\".\"events__y2026m09d26\";\n",
            sql);
    }

    [Fact]
    public void ArchivePartSql_MovesWithoutRegistryMutation()
    {
        string sql = Settings.ArchivePartSql("\"public\".\"events__Moscow__y2026m09d26\"", "archive");

        Assert.Contains("ALTER TABLE \"public\".\"events__Moscow__y2026m09d26\" SET SCHEMA \"archive\";", sql);
        Assert.DoesNotContain("UPDATE", sql);
    }

    [Fact]
    public void QualifiedName_QuotesAndEscapesBothParts()
    {
        Assert.Equal("\"we\"\"ird\".\"a\"\"b\"", SqlTemplate.QualifiedName("we\"ird", "a\"b"));
    }
}
