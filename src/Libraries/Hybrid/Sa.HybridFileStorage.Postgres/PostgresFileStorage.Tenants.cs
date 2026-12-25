using Npgsql;
using Sa.HybridFileStorage.Providers;

namespace Sa.HybridFileStorage.Postgres;

internal sealed partial class PostgresFileStorage : ITenantPartitions
{
    Task ITenantPartitions.ChangeAsync(int tenant, TenantStorageOperation operation, CancellationToken ct)
    {
        EnsureWritable();
        return _table.ChangeAsync(tenant, operation, ct);
    }

    async Task<TenantStorageStatistics> ITenantPartitions.StatisticsAsync(int tenant, CancellationToken ct)
    {
        try
        {
            var rows = await dataSource.ExecuteReaderListAsync(
                $"SELECT count(*), coalesce(sum(size),0)::bigint FROM {_qualifiedTableName} WHERE tenant_id=@tenant",
                static row => new TenantStorageStatistics(row.GetInt64(0), row.GetInt64(1)),
                [new NpgsqlParameter<int>("tenant", tenant)], ct).ConfigureAwait(false);
            return rows.Single();
        }
        catch (PostgresException ex) when (IsMissingTable(ex))
        {
            return new(0, 0);
        }
    }
}
