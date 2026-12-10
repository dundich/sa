using Npgsql;
using Testcontainers.PostgreSql;

namespace Sa.Data.PostgreSql.Fixture;

/// <summary>
/// One PostgreSQL container per test process, shared by every test class.
/// </summary>
/// <remarks>
/// <para>
/// Starting a PostgreSQL container costs about six seconds on a Docker host where one
/// <c>docker exec</c> takes ~1.2 s (container create, <c>initdb</c>, readiness probe, delete). A
/// container per test class paid that for every class: this project alone starts nineteen.
/// </para>
/// <para>
/// Isolation is preserved by giving every fixture its own database inside the shared server, created
/// on demand. Tests that create tables, partitions or extensions therefore see a private schema
/// space exactly as they did with a private container. The container itself is removed by
/// Testcontainers' resource reaper when the process exits.
/// </para>
/// </remarks>
public static class PostgresContainerPool
{
    private static readonly Lazy<Task<PostgreSqlContainer>> SharedContainer =
        new(StartAsync, LazyThreadSafetyMode.ExecutionAndPublication);

    /// <summary>The container every fixture of this process uses.</summary>
    public static Task<PostgreSqlContainer> GetAsync(string dockerImage)
    {
        if (!string.Equals(dockerImage, PostgreSqlFixtureSettings.Instance.DockerImage, StringComparison.Ordinal))
        {
            throw new NotSupportedException(
                $"The shared PostgreSQL container runs '{PostgreSqlFixtureSettings.Instance.DockerImage}', " +
                $"but the fixture asked for '{dockerImage}'. A custom image needs its own container.");
        }

        return SharedContainer.Value;
    }

    /// <summary>Creates a private database for one fixture and returns its connection string.</summary>
    public static async Task<string> CreateDatabaseAsync(PostgreSqlContainer container)
    {
        string database = $"sa_test_{Guid.CreateVersion7():N}";

        await using (var connection = new NpgsqlConnection(container.GetConnectionString()))
        {
            await connection.OpenAsync().ConfigureAwait(false);

            await using var command = new NpgsqlCommand($"CREATE DATABASE \"{database}\"", connection);
            await command.ExecuteNonQueryAsync().ConfigureAwait(false);
        }

        return new NpgsqlConnectionStringBuilder(container.GetConnectionString())
        {
            Database = database,
        }.ConnectionString;
    }

    private static async Task<PostgreSqlContainer> StartAsync()
    {
        var container = new PostgreSqlBuilder(PostgreSqlFixtureSettings.Instance.DockerImage).Build();
        await container.StartAsync().ConfigureAwait(false);
        return container;
    }
}
