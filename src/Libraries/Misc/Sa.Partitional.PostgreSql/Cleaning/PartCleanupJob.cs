using Sa.Partitional.PostgreSql.Cache;
using Sa.Schedule;

namespace Sa.Partitional.PostgreSql.Cleaning;

internal sealed class PartCleanupJob(IPartitionCleanupService cleaningService, IPartCache cache) : IJob
{
    public async Task ExecuteAsync(IJobContext context, CancellationToken cancellationToken)
    {
        try
        {
            await cleaningService.CleanAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            // Earlier batches can commit before a later table fails or the caller cancels.
            await cache.RemoveCacheAsync().ConfigureAwait(false);
        }
    }
}
