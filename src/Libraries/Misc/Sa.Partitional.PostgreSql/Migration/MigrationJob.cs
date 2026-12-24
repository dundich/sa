using Sa.Schedule;

namespace Sa.Partitional.PostgreSql.Migration;

internal sealed class MigrationJob(IPartitionMigrationService service) : IJob
{
    public async Task ExecuteAsync(IJobContext context, CancellationToken cancellationToken)
        => await service.MigrateAsync(cancellationToken).ConfigureAwait(false);
}
