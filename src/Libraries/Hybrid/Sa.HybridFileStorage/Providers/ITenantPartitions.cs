namespace Sa.HybridFileStorage.Providers;

/// <summary>Provider operations invoked after tenant management authorization.</summary>
public interface ITenantPartitions
{
    /// <summary>Ensure, detach or drop a tenant partition. Reject unsupported operations and unsafe transitions.</summary>
    Task ChangeAsync(int tenant, TenantStorageOperation operation, CancellationToken ct);
    /// <summary>Return physical totals for the requested tenant.</summary>
    Task<TenantStorageStatistics> StatisticsAsync(int tenant, CancellationToken ct);
}
