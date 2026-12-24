using Microsoft.Extensions.DependencyInjection;
using Sa.Data.PostgreSql.Fixture;
using Sa.HybridFileStorage.Domain;
using Sa.HybridFileStorage.Postgres;

namespace Sa.HybridFileStorage.PostgresTests;

/// <summary>
/// Reads against a database where nothing has been written yet. The table is created by the first
/// upload or by explicit provisioning, so a read that runs before either must
/// answer "not found" — a missing table is not an error, and in the hybrid chain an exception would
/// be treated as failover fuel (and surface as an aggregate exception when no storage answers).
/// </summary>
public sealed class PostgresFileStorageEmptyTableTests(
    PostgresFileStorageEmptyTableTests.Fixture fixture)
    : IClassFixture<PostgresFileStorageEmptyTableTests.Fixture>
{
    private const string NoTableKey = "empty_files";
    private const string NoSchemaKey = "empty_schema_files";

    public sealed class Fixture : PgDataSourceFixture<IFileStorage>
    {
        public Fixture()
        {
            Register(NoTableKey, schema: null);
            Register(NoSchemaKey, schema: "absent_schema");
        }

        public IFileStorage NoTable => ServiceProvider.GetRequiredKeyedService<IFileStorage>(NoTableKey);

        public IFileStorage NoSchema => ServiceProvider.GetRequiredKeyedService<IFileStorage>(NoSchemaKey);

        private void Register(string key, string? schema)
            => Services.AddSaPostgreSqlFileStorageChained(key, b => b.Options(ob => ob.Configure(o =>
                {
                    o.TableName = key;
                    o.SchemaName = schema;
                })))
                .AddDataSource(b => b.Options(ob => ob.Configure(o => o.ConnectionString = ConnectionString)));
    }

    [Fact]
    public Task ReadsOnAMissingTable_AnswerNotFound() => AssertNotFound(fixture.NoTable);

    [Fact]
    public Task ReadsOnAMissingSchema_AnswerNotFound() => AssertNotFound(fixture.NoSchema);

    [Fact]
    public async Task ReadOnlyProjectionDoesNotNeedTheProvisioningRegistry()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var connection = await fixture.DataSource.OpenDbConnectionAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            CREATE VIEW public.read_projection AS
            SELECT 42 AS tenant_id, 'a.txt'::text AS path, 1::bigint AS size,
                   now() AS created_at, now() AS modified_at, gen_random_uuid() AS version,
                   NULL::text AS content_type, NULL::timestamptz AS expires_at, NULL::jsonb AS metadata,
                   'x'::bytea AS data
            """;
        await command.ExecuteNonQueryAsync(ct);
        var storage = new PostgresFileStorage(fixture.DataSource, new PostgresFileStorageOptions
        {
            TableName = "read_projection",
            IsReadOnly = true
        });
        const string key = "pg://share/42/a.txt";
        Assert.Equal(1, (await storage.GetMetadataAsync(key, ct))?.Length);
        Assert.True(await storage.DownloadAsync(key, (_, _) => Task.CompletedTask, ct));
        Assert.Null(await storage.GetMetadataAsync("pg://share/43/a.txt", ct));
    }

    private static async Task AssertNotFound(IFileStorage storage)
    {
        const string fileId = "pg://share/1/1773210911/never-uploaded.bin";
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;

        Assert.Null(await storage.GetMetadataAsync(fileId, cancellationToken));

        bool called = false;

        bool found = await storage.DownloadAsync(
            fileId,
            (_, _) => { called = true; return Task.CompletedTask; },
            cancellationToken);

        Assert.False(found);
        Assert.False(called);

        Assert.False(await storage.DeleteAsync(fileId, cancellationToken));
    }
}
