using Sa.Partitional.PostgreSql.Cache;
using Sa.Schedule;

namespace Sa.Partitional.PostgreSql.Migration;

internal sealed class MigrationJob(IPartitionMigrationService service, IPartCache cache) : IJob
{
    public async Task ExecuteAsync(IJobContext context, CancellationToken cancellationToken)
    {
        try
        {
            await service.MigrateAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            // Earlier batches can commit before a later table fails or the caller cancels.
            await cache.RemoveCacheAsync().ConfigureAwait(false);
        }
    }
}
