using Sa.Schedule;

namespace Sa.Partitional.PostgreSql.Cleaning;

internal sealed class PartCleanupJob(IPartitionCleanupService service) : IJob
{
    public async Task ExecuteAsync(IJobContext context, CancellationToken cancellationToken)
        => await service.CleanAsync(cancellationToken).ConfigureAwait(false);
}
