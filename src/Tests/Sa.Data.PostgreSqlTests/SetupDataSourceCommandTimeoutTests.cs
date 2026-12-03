using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Npgsql;
using Sa.Data.PostgreSql;

namespace Sa.Data.PostgreSqlTests;

/// <summary>
/// <see cref="PgDataSourceOptions.CommandTimeout"/>: таймаут команды (секунды) поверх ключа
/// <c>Command Timeout</c> в строке подключения.
/// </summary>
/// <remarks>
/// База не поднимается: проверяется только собранная строка подключения — создание
/// <see cref="NpgsqlDataSource"/> соединения не открывает.
/// </remarks>
public sealed class SetupDataSourceCommandTimeoutTests
{
    const string ValidConnectionString = "Host=127.0.0.1;Database=postgres;Username=u;Password=p";

    [Fact]
    public void CommandTimeout_IsAppliedToTheOwnedConnectionString()
    {
        var services = new ServiceCollection();
        services.AddSaPostgreSqlDataSource(o => o.Options(ob => ob.Configure(x =>
        {
            x.ConnectionString = ValidConnectionString;
            x.CommandTimeout = 45;
        })));

        using var provider = services.BuildServiceProvider();
        using var dataSource = provider.GetRequiredService<IPgDataSource>();

        var builder = new NpgsqlConnectionStringBuilder(dataSource.GetConnectionString());

        Assert.Equal(45, builder.CommandTimeout);
        // Остальные параметры строки сохраняются.
        Assert.Equal("127.0.0.1", builder.Host);
        Assert.Equal("postgres", builder.Database);
    }

    [Fact]
    public void CommandTimeout_OverridesTheConnectionStringKey()
    {
        var services = new ServiceCollection();
        services.AddSaPostgreSqlDataSource(o => o.Options(ob => ob.Configure(x =>
        {
            x.ConnectionString = ValidConnectionString + ";Command Timeout=180";
            x.CommandTimeout = 45;
        })));

        using var provider = services.BuildServiceProvider();
        using var dataSource = provider.GetRequiredService<IPgDataSource>();

        Assert.Equal(45, new NpgsqlConnectionStringBuilder(dataSource.GetConnectionString()).CommandTimeout);
    }

    [Fact]
    public void NullCommandTimeout_KeepsTheConnectionStringKey()
    {
        var services = new ServiceCollection();
        services.AddSaPostgreSqlDataSource(o => o.Options(ob => ob.Configure(x =>
        {
            x.ConnectionString = ValidConnectionString + ";Command Timeout=180";
            x.CommandTimeout = null;
        })));

        using var provider = services.BuildServiceProvider();
        using var dataSource = provider.GetRequiredService<IPgDataSource>();

        Assert.Equal(180, new NpgsqlConnectionStringBuilder(dataSource.GetConnectionString()).CommandTimeout);
    }

    [Fact]
    public void ZeroCommandTimeout_IsAccepted_AsNoLimit()
    {
        // 0 у Npgsql — «без ограничения», а не «мгновенный таймаут»; это же значение уходит в строку.
        var services = new ServiceCollection();
        services.AddSaPostgreSqlDataSource(o => o.Options(ob => ob.Configure(x =>
        {
            x.ConnectionString = ValidConnectionString;
            x.CommandTimeout = 0;
        })));

        using var provider = services.BuildServiceProvider();
        using var dataSource = provider.GetRequiredService<IPgDataSource>();

        Assert.Equal(0, new NpgsqlConnectionStringBuilder(dataSource.GetConnectionString()).CommandTimeout);
    }

    [Fact]
    public void NegativeCommandTimeout_FailsValidation()
    {
        var services = new ServiceCollection();
        services.AddSaPostgreSqlDataSource(o => o.Options(ob => ob.Configure(x =>
        {
            x.ConnectionString = ValidConnectionString;
            x.CommandTimeout = -1;
        })));

        using var provider = services.BuildServiceProvider();

        var ex = Assert.Throws<OptionsValidationException>(() =>
            provider.GetRequiredService<IOptions<PgDataSourceOptions>>().Value);

        Assert.Contains("CommandTimeout cannot be negative", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void CommandTimeout_IsBoundFromConfiguration()
    {
        IConfiguration configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Postgres:ConnectionString"] = ValidConnectionString,
                ["Postgres:CommandTimeout"] = "180",
            })
            .Build();

        var services = new ServiceCollection();
        services.AddSingleton(configuration);
        services.AddSaPostgreSqlDataSource(b => b.FromConfiguration("Postgres"));

        using var provider = services.BuildServiceProvider();
        using var dataSource = provider.GetRequiredService<IPgDataSource>();

        Assert.Equal(180, new NpgsqlConnectionStringBuilder(dataSource.GetConnectionString()).CommandTimeout);
    }
}
