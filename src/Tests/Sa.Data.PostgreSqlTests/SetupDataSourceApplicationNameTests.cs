using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Npgsql;
using Sa.Data.PostgreSql;

namespace Sa.Data.PostgreSqlTests;

/// <summary>
/// <see cref="PgDataSourceOptions.ApplicationName"/>: отдельная опция, которая перекрывает
/// ключ <c>Application Name</c> в строке подключения и попадает в строку собственного пула.
/// </summary>
/// <remarks>
/// База не поднимается: проверяется только собранная строка подключения — создание
/// <see cref="NpgsqlDataSource"/> соединения не открывает.
/// </remarks>
public sealed class SetupDataSourceApplicationNameTests
{
    const string ValidConnectionString = "Host=127.0.0.1;Database=postgres;Username=u;Password=p";

    [Fact]
    public void ApplicationName_IsAppliedToTheOwnedConnectionString()
    {
        var services = new ServiceCollection();
        services.AddSaPostgreSqlDataSource(o => o.Options(ob => ob.Configure(x =>
        {
            x.ConnectionString = ValidConnectionString;
            x.ApplicationName = "orders-api";
        })));

        using var provider = services.BuildServiceProvider();
        using var dataSource = provider.GetRequiredService<IPgDataSource>();

        var builder = new NpgsqlConnectionStringBuilder(dataSource.GetConnectionString());

        Assert.Equal("orders-api", builder.ApplicationName);
        // Остальные параметры строки сохраняются: имя дописывается, а не заменяет строку.
        Assert.Equal("127.0.0.1", builder.Host);
        Assert.Equal("postgres", builder.Database);
        Assert.Equal("u", builder.Username);
    }

    [Fact]
    public void ApplicationName_OverridesTheConnectionStringKey()
    {
        // Явная опция — последнее слово: ключ внутри строки (в т.ч. пришедший из конфигурации)
        // перекрывается, но не удаляется вместе с остальными настройками.
        var services = new ServiceCollection();
        services.AddSaPostgreSqlDataSource(o => o.Options(ob => ob.Configure(x =>
        {
            x.ConnectionString = ValidConnectionString + ";Application Name=from-string";
            x.ApplicationName = "from-options";
        })));

        using var provider = services.BuildServiceProvider();
        using var dataSource = provider.GetRequiredService<IPgDataSource>();

        var builder = new NpgsqlConnectionStringBuilder(dataSource.GetConnectionString());

        Assert.Equal("from-options", builder.ApplicationName);
        Assert.Equal("postgres", builder.Database);
    }

    [Fact]
    public void EmptyApplicationName_KeepsTheConnectionStringKey()
    {
        // Пустое значение — «не задано»: строка не переписывается, действует её собственный ключ.
        var services = new ServiceCollection();
        services.AddSaPostgreSqlDataSource(o => o.Options(ob => ob.Configure(x =>
        {
            x.ConnectionString = ValidConnectionString + ";Application Name=from-string";
            x.ApplicationName = "   ";
        })));

        using var provider = services.BuildServiceProvider();
        using var dataSource = provider.GetRequiredService<IPgDataSource>();

        var builder = new NpgsqlConnectionStringBuilder(dataSource.GetConnectionString());

        Assert.Equal("from-string", builder.ApplicationName);
    }

    [Fact]
    public void EmptyApplicationName_WithoutTheKey_LeavesItUnset()
    {
        var services = new ServiceCollection();
        services.AddSaPostgreSqlDataSource(o => o.Options(ob => ob.Configure(x =>
        {
            x.ConnectionString = ValidConnectionString;
            x.ApplicationName = null;
        })));

        using var provider = services.BuildServiceProvider();
        using var dataSource = provider.GetRequiredService<IPgDataSource>();

        var builder = new NpgsqlConnectionStringBuilder(dataSource.GetConnectionString());

        Assert.True(string.IsNullOrEmpty(builder.ApplicationName));
    }

    [Fact]
    public void ApplicationName_IsNormalised()
    {
        var services = new ServiceCollection();
        services.AddSaPostgreSqlDataSource(o => o.Options(ob => ob.Configure(x =>
        {
            x.ConnectionString = ValidConnectionString;
            x.ApplicationName = "  orders-api  ";
        })));

        using var provider = services.BuildServiceProvider();

        Assert.Equal("orders-api", provider.GetRequiredService<IOptions<PgDataSourceOptions>>().Value.ApplicationName);
    }

    [Fact]
    public void ApplicationName_IsBoundFromConfiguration()
    {
        IConfiguration configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Postgres:ConnectionString"] = ValidConnectionString,
                ["Postgres:ApplicationName"] = "orders-api",
            })
            .Build();

        var services = new ServiceCollection();
        services.AddSingleton(configuration);
        services.AddSaPostgreSqlDataSource(b => b.FromConfiguration("Postgres"));

        using var provider = services.BuildServiceProvider();
        using var dataSource = provider.GetRequiredService<IPgDataSource>();

        Assert.Equal("orders-api", new NpgsqlConnectionStringBuilder(dataSource.GetConnectionString()).ApplicationName);
    }

    [Fact]
    public void ApplicationName_IsPerKey()
    {
        var services = new ServiceCollection();
        services.AddSaPostgreSqlDataSource("db1", o => o.Options(ob => ob.Configure(x =>
        {
            x.ConnectionString = ValidConnectionString;
            x.ApplicationName = "db1-app";
        })));
        services.AddSaPostgreSqlDataSource("db2", o => o.Options(ob => ob.Configure(x =>
        {
            x.ConnectionString = ValidConnectionString;
            x.ApplicationName = "db2-app";
        })));

        using var provider = services.BuildServiceProvider();
        using var db1 = provider.GetRequiredKeyedService<IPgDataSource>("db1");
        using var db2 = provider.GetRequiredKeyedService<IPgDataSource>("db2");

        Assert.Equal("db1-app", new NpgsqlConnectionStringBuilder(db1.GetConnectionString()).ApplicationName);
        Assert.Equal("db2-app", new NpgsqlConnectionStringBuilder(db2.GetConnectionString()).ApplicationName);
    }

    [Fact]
    public void ApplicationName_IsIgnoredForABorrowedDataSource()
    {
        // Пул заёмный: переписать его строку нельзя, поэтому имя задаётся на регистрации
        // NpgsqlDataSource, а опция молча не применяется (это же записано в XML-doc и Readme).
        var borrowed = NpgsqlDataSource.Create(ValidConnectionString + ";Application Name=borrowed-app");
        try
        {
            var services = new ServiceCollection();
            services.AddSingleton<NpgsqlDataSource>(borrowed);
            services.AddSaPostgreSqlDataSource(o => o.Options(ob => ob.Configure(x => x.ApplicationName = "ignored")));

            using var provider = services.BuildServiceProvider();
            using var dataSource = provider.GetRequiredService<IPgDataSource>();

            Assert.Equal("borrowed-app", new NpgsqlConnectionStringBuilder(dataSource.GetConnectionString()).ApplicationName);
        }
        finally
        {
            borrowed.Dispose();
        }
    }
}
