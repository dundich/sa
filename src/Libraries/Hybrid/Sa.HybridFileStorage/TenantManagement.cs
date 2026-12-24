using Sa.HybridFileStorage.Domain;
using System.Collections.Concurrent;

namespace Sa.HybridFileStorage;

/// <summary>Individually authorized operations on one tenant in one basket.</summary>
public enum TenantStorageOperation
{
    /// <summary>Provision a tenant partition.</summary>
    Ensure,
    /// <summary>Read physical file totals.</summary>
    Statistics,
    /// <summary>Block new operations locally and revoke matching sessions.</summary>
    Suspend,
    /// <summary>Clear a local suspension.</summary>
    Resume,
    /// <summary>Detach a live PostgreSQL partition.</summary>
    Detach,
    /// <summary>Destroy a previously detached partition.</summary>
    Drop
}

/// <summary>Physical file count and payload bytes. Bytes are unknown if any size is unavailable.</summary>
public sealed record TenantStorageStatistics(long FileCount, long? Bytes);

/// <summary>Application policy for trusted tenant management, independent of file permissions.</summary>
public interface ITenantStorageAuthorization
{
    /// <summary>Check the calling principal and the exact operation, tenant and basket.</summary>
    ValueTask<bool> AuthorizeAsync(int tenantId, string basket, TenantStorageOperation operation, CancellationToken ct);
}

/// <summary>Opt-in trusted management scoped to one basket and tenant per call.</summary>
public interface ITenantStorageManager
{
    /// <summary>Provision the PostgreSQL partition on demand.</summary>
    Task EnsureAsync(int tenantId, string basket, CancellationToken ct = default);
    /// <summary>Count physical files, including copies across providers.</summary>
    Task<TenantStorageStatistics> GetStatisticsAsync(int tenantId, string basket, CancellationToken ct = default);
    /// <summary>Block local access and revoke all sessions covering this tenant and basket.</summary>
    Task SuspendAsync(int tenantId, string basket, CancellationToken ct = default);
    /// <summary>Clear local suspension. Does not recreate detached partitions or sessions.</summary>
    Task ResumeAsync(int tenantId, string basket, CancellationToken ct = default);
    /// <summary>Detach the active PostgreSQL partition after suspension.</summary>
    Task DetachAsync(int tenantId, string basket, CancellationToken ct = default);
    /// <summary>Irreversibly remove a registry-verified detached PostgreSQL partition.</summary>
    Task DropAsync(int tenantId, string basket, CancellationToken ct = default);
}

internal interface ITenantPartitions
{
    Task ChangeAsync(int tenant, TenantStorageOperation operation, CancellationToken ct);
    Task<TenantStorageStatistics> StatisticsAsync(int tenant, CancellationToken ct);
}

internal sealed class TenantGate
{
    internal ConcurrentDictionary<(int, string), byte> Blocked { get; } = new();

    internal void Check(int tenant, string basket)
    {
        if (Blocked.ContainsKey((tenant, basket))) throw new UnauthorizedAccessException("Tenant storage suspended.");
    }
}

internal sealed class TenantStorageManager(HybridRuntime runtime, ITenantStorageAuthorization policy,
    IStorageAudit audit, AccessRegistry? registry) : ITenantStorageManager
{
    public Task EnsureAsync(int tenantId, string basket, CancellationToken ct)
        => RunAsync(tenantId, basket, TenantStorageOperation.Ensure, ct);
    public Task<TenantStorageStatistics> GetStatisticsAsync(int tenantId, string basket, CancellationToken ct)
        => RunAsync(tenantId, basket, TenantStorageOperation.Statistics, ct);
    public Task SuspendAsync(int tenantId, string basket, CancellationToken ct)
        => RunAsync(tenantId, basket, TenantStorageOperation.Suspend, ct);
    public Task ResumeAsync(int tenantId, string basket, CancellationToken ct)
        => RunAsync(tenantId, basket, TenantStorageOperation.Resume, ct);
    public Task DetachAsync(int tenantId, string basket, CancellationToken ct)
        => RunAsync(tenantId, basket, TenantStorageOperation.Detach, ct);
    public Task DropAsync(int tenantId, string basket, CancellationToken ct)
        => RunAsync(tenantId, basket, TenantStorageOperation.Drop, ct);

    private async Task<TenantStorageStatistics> RunAsync(int tenant, string basket, TenantStorageOperation op, CancellationToken ct)
    {
        var entry = new StorageAuditEvent(Guid.NewGuid(), "tenant." + op, StorageAuditOutcome.Allowed,
            tenant, StoragePermissions.None, basket, null);
        var outcome = StorageAuditOutcome.Failed;
        try
        {
            ArgumentOutOfRangeException.ThrowIfNegative(tenant);
            StorageNaming.ValidateBasket(basket, nameof(basket));
            ct.ThrowIfCancellationRequested();
            if (!await policy.AuthorizeAsync(tenant, basket, op, ct).ConfigureAwait(false))
            {
                outcome = StorageAuditOutcome.Denied;
                throw new UnauthorizedAccessException();
            }
            ct.ThrowIfCancellationRequested();
            audit.Record(entry);
            var result = await ExecuteAsync(tenant, basket, op, ct).ConfigureAwait(false);
            outcome = StorageAuditOutcome.Succeeded;
            return result;
        }
        catch (OperationCanceledException)
        {
            outcome = StorageAuditOutcome.Cancelled;
            throw;
        }
        finally
        {
            audit.Record(entry with { Outcome = outcome });
        }
    }

    private async Task<TenantStorageStatistics> ExecuteAsync(int tenant, string basket, TenantStorageOperation op, CancellationToken ct)
    {
        var providers = runtime.Container.GetBasket(basket);
        if (providers.Count == 0) throw new HybridFileStorageNoAvailableException();
        var blocked = runtime.Gate!.Blocked;
        if (op == TenantStorageOperation.Statistics) return await CountAsync(providers, tenant, ct).ConfigureAwait(false);
        if (op == TenantStorageOperation.Resume) { blocked.TryRemove((tenant, basket), out _); }
        else if (op == TenantStorageOperation.Suspend)
        {
            blocked[(tenant, basket)] = 0;
            registry?.RevokeTenant(tenant, basket);
        }
        else
        {
            if (providers is not [ITenantPartitions partitions] || providers[0].IsReadOnly) throw new NotSupportedException();
            if (op != TenantStorageOperation.Ensure && !blocked.ContainsKey((tenant, basket)))
                throw new InvalidOperationException("Suspend the tenant before detaching or dropping.");
            await partitions.ChangeAsync(tenant, op, ct).ConfigureAwait(false);
        }
        return new(0, 0);
    }

    private static async Task<TenantStorageStatistics> CountAsync(IReadOnlyList<IFileStorage> providers, int tenant, CancellationToken ct)
    {
        long count = 0;
        long? bytes = 0;
        foreach (var provider in providers)
        {
            if (provider is ITenantPartitions partitions)
            {
                var stats = await partitions.StatisticsAsync(tenant, ct).ConfigureAwait(false);
                count = checked(count + stats.FileCount);
                bytes = checked(bytes + stats.Bytes);
                continue;
            }
            if (provider is not IFileBrowser browser) throw new NotSupportedException();
            var scan = new StorageScan(tenant, "", new FolderQuery { View = FolderView.RecursiveFiles });
            await foreach (var item in browser.EnumerateAsync(scan, ct).ConfigureAwait(false))
            {
                if (item.Id.TenantId != tenant) throw new UnauthorizedAccessException();
                count++;
                bytes = checked(bytes + item.Metadata?.Length);
            }
        }
        return new(count, bytes);
    }
}
