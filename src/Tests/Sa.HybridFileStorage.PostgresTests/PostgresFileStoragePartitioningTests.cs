using Npgsql;
using Sa.HybridFileStorage.Domain;
using Sa.HybridFileStorage.Postgres;
using System.Text;

namespace Sa.HybridFileStorage.PostgresTests;

public sealed class PostgresFileStoragePartitioningTests(
    PostgresFileStoragePartitioningTests.Fixture fixture)
    : IClassFixture<PostgresFileStoragePartitioningTests.Fixture>
{
    private const string TableName = "tenant_files";

    public sealed class Fixture : PostgresFileStorageFixture
    {
        public Fixture() : base(TableName) { }
    }

    [Fact]
    public async Task CreatesOneTenantLeaf()
    {
        using var content = new MemoryStream(Encoding.UTF8.GetBytes("monthly"));

        await fixture.Sub.UploadAsync(
            new UploadFileInput { FileName = "m.txt", TenantId = 11 },
            content, fixture.CancellationToken);

        List<string> partitions = await fixture.DataSource.ExecuteReaderListAsync(
            """
            WITH RECURSIVE tree AS (
                SELECT c.oid, c.relname
                FROM pg_class c
                JOIN pg_namespace n ON n.oid = c.relnamespace
                WHERE n.nspname = 'public' AND c.relname = @table
                UNION ALL
                SELECT child.oid, child.relname
                FROM tree t
                JOIN pg_inherits i ON i.inhparent = t.oid
                JOIN pg_class child ON child.oid = i.inhrelid
            )
            SELECT relname FROM tree WHERE relname <> @table
            """,
            reader => reader.GetString(0),
            [new NpgsqlParameter<string>("table", TableName)],
            fixture.CancellationToken);

        Assert.EndsWith("_t11", Assert.Single(partitions));
    }
}
