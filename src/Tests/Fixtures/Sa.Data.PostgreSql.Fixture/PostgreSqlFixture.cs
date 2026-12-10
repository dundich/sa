using Sa.Fixture;
using Testcontainers.PostgreSql;

namespace Sa.Data.PostgreSql.Fixture;


/// <summary>
/// <seealso href="https://blog.jetbrains.com/dotnet/2023/10/24/how-to-use-testcontainers-with-dotnet-unit-tests/"/>
/// </summary>
/// <remarks>
/// The server comes from <see cref="PostgresContainerPool"/>: one container per test process, and a
/// private database per fixture. Starting a container per class cost about six seconds a class.
/// </remarks>
public abstract class PostgreSqlFixture<TSub, TSettings> : SaFixture<TSub, TSettings>
    where TSettings : PostgreSqlFixtureSettings
    where TSub : notnull
{
    private PostgreSqlContainer? container;
    private string? connectionString;

    protected PostgreSqlFixture(TSettings settings)
        : base(settings)
    {
    }

    public virtual string ConnectionString => connectionString
        ?? throw new InvalidOperationException("The fixture has not been initialized yet.");

    public string ContainerId => container?.Id ?? string.Empty;

    public override async ValueTask InitializeAsync()
    {
        await base.InitializeAsync();

        container = await PostgresContainerPool.GetAsync(Settings.DockerImage).ConfigureAwait(false);
        connectionString = await PostgresContainerPool.CreateDatabaseAsync(container).ConfigureAwait(false);
    }

    public override ValueTask DisposeAsync() => base.DisposeAsync();
}
