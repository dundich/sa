namespace Sa.Partitional.PostgreSql.SqlBuilder;

internal sealed class SqlBuilderFactory(IPartitionSettingsBuilder configuration) : ISqlBuilderFactory
{
    public ISqlBuilder Create() => new SqlBuilder(configuration.Build());
}
