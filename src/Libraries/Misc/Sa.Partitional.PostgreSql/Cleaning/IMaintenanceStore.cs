namespace Sa.Partitional.PostgreSql.Cleaning;

internal interface IMaintenanceStore
{
    IAsyncEnumerable<PartByRangeInfo> Candidates(ITableSettings table, DateTimeOffset until, CancellationToken ct);
    Task<PartitionCleanupItem> InspectAsync(ITableSettings table, PartByRangeInfo part, CleanupRun run, CancellationToken ct);
    Task<int> PruneBranchesAsync(string tableName, CleanupRun run, CancellationToken ct);
    Task<PartitionStatistics> MeasureAsync(ITableSettings table, CancellationToken ct);
}
