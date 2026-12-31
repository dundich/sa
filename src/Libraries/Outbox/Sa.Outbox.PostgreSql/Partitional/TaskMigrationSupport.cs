using Sa.Outbox.Partitional;
using Sa.Outbox.PostgreSql.Configuration;
using Sa.Partitional.PostgreSql;

namespace Sa.Outbox.PostgreSql.Partitional;

internal sealed class TaskMigrationSupport(IOutboxPartitionalSupport? partitionalSupport, bool useDefaultPartition = false) : IPartTableMigrationSupport
{
    public async Task<StrOrNum[][]> GetPartsAsync(CancellationToken cancellationToken)
    {
        if (partitionalSupport == null) return [];

        IReadOnlyCollection<OutboxTenantPartPair> parts = await partitionalSupport.GetTaskParts(cancellationToken);

        return [.. parts.Select(c => new StrOrNum[] { c.TenantId, PgOutboxPartitionNames.RequireKey(c.Part, useDefaultPartition) })];
    }
}
