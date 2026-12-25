using Npgsql;
using Sa.Data.PostgreSql;

namespace Sa.Data.PostgreSqlTests;

public sealed class PublicContractTests
{
    [Fact]
    public void SharesPool_RequiresPoolIdentityEvenWithEqualSettings()
    {
        const string connection = "Host=localhost;Username=u;Database=test";
        using var pool = NpgsqlDataSource.Create(connection);
        using var first = IPgDataSource.Create(pool);
        using var second = IPgDataSource.Create(pool);
        using var independent = IPgDataSource.Create(connection);
        Assert.True(PgDataSourceResolver.SharesPool(first, second));
        Assert.False(PgDataSourceResolver.SharesPool(first, independent));
    }
}
