using Sa.Partitional.PostgreSql.Cache;

namespace Sa.Partitional.PostgreSql;


internal sealed class PartitionManager(IPartCache cache, IPartitionMigrationService migrationService, IPartitionCleanupService cleanup, ISqlBuilder tables) : IPartitionManager
{
    public IAsyncEnumerable<PartitionCleanupItem> PlanCleanupAsync(CancellationToken cancellationToken)
        => cleanup.PlanCleanupAsync(cancellationToken);
    public IAsyncEnumerable<PartitionCleanupItem> PlanCleanupAsync(string tableName, CancellationToken cancellationToken)
        => cleanup.PlanCleanupAsync(tableName, cancellationToken);
    public Task<PartitionStatistics> GetStatisticsAsync(CancellationToken cancellationToken)
        => cleanup.GetStatisticsAsync(cancellationToken);
    public Task<PartitionStatistics> GetStatisticsAsync(string tableName, CancellationToken cancellationToken)
        => cleanup.GetStatisticsAsync(tableName, cancellationToken);

    public Task<PartitionMigrationResult> MigrateAsync(string tableName, CancellationToken cancellationToken)
        => migrationService.MigrateAsync(tables.ResolveTable(tableName).FullName, cancellationToken);

    public Task<PartitionCleanupResult> CleanAsync(string tableName, CancellationToken cancellationToken)
        => cleanup.CleanAsync(tableName, cancellationToken);

    public Task<bool> WaitMigrationAsync(TimeSpan timeout, CancellationToken cancellationToken = default)
        => migrationService.WaitMigrationAsync(timeout, cancellationToken);

    public Task<PartitionCleanupResult> CleanAsync(CancellationToken cancellationToken = default)
        => cleanup.CleanAsync(cancellationToken);

    public Task<PartitionCleanupResult> CleanAsync(DateTimeOffset toDate, CancellationToken cancellationToken = default)
        => cleanup.CleanAsync(toDate, cancellationToken);

    public Task EnsureListAsync(string tableName, StrOrNum[] partValues, CancellationToken cancellationToken = default)
        => cache.EnsureListAsync(tableName, partValues, cancellationToken);

    public Task EnsureRangeAsync(string tableName, DateTimeOffset periodStart, CancellationToken cancellationToken)
        => EnsureRangeAsync(tableName, periodStart, [], cancellationToken);

    public Task EnsureRangeAsync(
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
