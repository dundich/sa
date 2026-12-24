using Sa.Partitional.PostgreSql.Cache;

namespace Sa.Partitional.PostgreSql;


internal sealed class PartitionManager(IPartCache cache, IPartitionMigrationService migrationService, IPartitionCleanupService cleanup) : IPartitionManager
{
    public Task<bool> WaitMigrationAsync(TimeSpan timeout, CancellationToken cancellationToken = default)
        => migrationService.WaitMigrationAsync(timeout, cancellationToken);

    public Task<int> CleanAsync(CancellationToken cancellationToken = default)
        => cleanup.CleanAsync(cancellationToken);

    public Task<int> CleanAsync(DateTimeOffset toDate, CancellationToken cancellationToken = default)
        => cleanup.CleanAsync(toDate, cancellationToken);

    public Task EnsureListAsync(string tableName, StrOrNum[] partValues, CancellationToken cancellationToken = default)
        => cache.EnsureListAsync(tableName, partValues, cancellationToken);

    public Task EnsurePartsAsync(
        string tableName,
        DateTimeOffset periodStart,
        StrOrNum[] partValues,
        CancellationToken cancellationToken = default)
        => cache.EnsureCacheAsync(tableName, periodStart, partValues, cancellationToken);

    public Task<PartitionMigrationResult> MigrateAsync(DateTimeOffset[] dates, CancellationToken cancellationToken = default)
        => migrationService.MigrateAsync(dates, cancellationToken);

    public Task<PartitionMigrationResult> MigrateAsync(CancellationToken cancellationToken = default)
        => migrationService.MigrateAsync(cancellationToken);
}
