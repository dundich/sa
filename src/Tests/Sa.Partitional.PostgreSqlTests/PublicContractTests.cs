using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Sa.Data.PostgreSql;
using Sa.Partitional.PostgreSql;

namespace Sa.Partitional.PostgreSqlTests;

public sealed class PublicContractTests
{
    [Fact]
    public void RepositoryOnly_UsesSharedPoolWithoutSchedulingMaintenance()
    {
        using var pool = IPgDataSource.Create("Host=localhost;Username=u;Database=test");
        var services = new ServiceCollection().AddSingleton(typeof(ILogger<>), typeof(NullLogger<>)).AddSingleton(pool);
        Assert.Throws<ArgumentException>(() => services.AddSaPartitionRepository(" "));
        Assert.Throws<ArgumentException>(() => services.AddSaPartitionRepository("default"));
        services.AddSaPartitionRepository("files");
        Assert.Throws<InvalidOperationException>(() => services.AddSaPartitionRepository("files"));
        Assert.Throws<InvalidOperationException>(() => services.AddSaPartitional("files", static _ => { }));
        services.ConfigureSaPartitional("files", static _ => { });
        using var provider = services.BuildServiceProvider();
        Assert.NotNull(provider.GetRequiredKeyedService<IPartRepository>("files"));
        Assert.Null(provider.GetKeyedService<IPartitionManager>("files"));
    }
}
