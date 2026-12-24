using Sa.HybridFileStorage.Domain;

namespace Sa.HybridFileStorage;

/// <summary>Tenant selection and enforcement for the application facade.</summary>
public enum TenantMode
{
    /// <summary>Use the configured tenant for every operation.</summary>
    SingleTenant,
    /// <summary>Allow explicit tenant selection. An omitted tenant defaults to zero.</summary>
    MultiTenant,
    /// <summary>Restrict each DI scope to the tenant provided by ITenantContext.</summary>
    StrictMultiTenant
}

/// <summary>Trusted tenant identity for one DI scope. Throw if no identity is available.</summary>
public interface ITenantContext
{
    /// <summary>A non-negative tenant identifier, stable for the lifetime of the scope.</summary>
    int TenantId { get; }
}

/// <summary>Explicitly selected tenant for creating baskets.</summary>
public sealed class TenantFileStorage
{
    private readonly IHybridFileStorage _storage;

    internal TenantFileStorage(IHybridFileStorage storage, int tenantId)
    {
        _storage = storage;
        TenantId = tenantId;
    }

    /// <summary>Tenant applied to every basket created here.</summary>
    public int TenantId { get; }

    /// <summary>Gets a basket within this tenant.</summary>
    public FileBasket GetBasket(string basket) => _storage.GetBasket(basket).ForTenant(TenantId);
}

/// <summary>Access session limited to approved tenants and permissions.</summary>
public interface IStorageAccess : IHybridFileStorage, IAsyncDisposable
{
    /// <summary>Current usage snapshot, also available after revocation.</summary>
    StorageAccessUsage Usage { get; }

    /// <summary>Identifier for auditing and authorized revocation.</summary>
    Guid SessionId { get; }

    /// <summary>Scheduled expiration in UTC, or null without a time limit.</summary>
    DateTimeOffset? ExpiresAt { get; }

    /// <summary>Copies an exact key to a tenant and basket, retaining the relative name.</summary>
    Task<StorageResult> CopyToTenantAsync(FileId source, int tenantId, string basket, CancellationToken cancellationToken = default);

    /// <summary>Moves an exact key. Compatible Access routes use a PostgreSQL transaction, filesystem rename or S3 copy followed by conditional deletion.</summary>
    Task<FileMoveResult> MoveToTenantAsync(FileId source, int tenantId, string basket, CancellationToken cancellationToken = default);
}

/// <summary>Tenant configuration and basket selection.</summary>
public static class TenantExtensions
{
    /// <summary>Selects a mode. Only SingleTenant accepts a fixed tenant ID, which defaults to zero.</summary>
    public static IHybridFileStorageConfiguration UseTenancy(this IHybridFileStorageConfiguration configuration,
        TenantMode mode, int? tenantId = null)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        if (!Enum.IsDefined(mode)) throw new ArgumentOutOfRangeException(nameof(mode));
        if (tenantId is < 0) throw new ArgumentOutOfRangeException(nameof(tenantId));
        if (mode != TenantMode.SingleTenant && tenantId.HasValue)
            throw new ArgumentException("Only SingleTenant accepts a fixed tenant ID.", nameof(tenantId));
        Builder(configuration).SetTenancy(mode, tenantId ?? 0);
        return configuration;
    }

    /// <summary>Enables the scoped authorization factory. Application policy and audit services are required.</summary>
    public static IHybridFileStorageConfiguration EnableAccess(this IHybridFileStorageConfiguration configuration, TimeSpan? sessionTtl = null)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        var ttl = sessionTtl;
        if (ttl < TimeSpan.FromMilliseconds(1) || ttl > TimeSpan.FromMilliseconds(uint.MaxValue - 1))
            throw new ArgumentOutOfRangeException(nameof(sessionTtl));
        var builder = Builder(configuration);
        builder.AccessEnabled = true;
        builder.AccessLifetime = ttl;
        return configuration;
    }

    /// <summary>Enable trusted tenant operations. Requires ITenantStorageAuthorization and IStorageAudit.</summary>
    public static IHybridFileStorageConfiguration EnableTenantManagement(this IHybridFileStorageConfiguration configuration)
    {
        Builder(configuration).ManagementEnabled = true;
        return configuration;
    }

    private static HybridStorageBuilder Builder(IHybridFileStorageConfiguration configuration)
        => configuration as HybridStorageBuilder ?? throw new NotSupportedException("Use AddSaHybridFileStorage to configure tenancy.");

    /// <summary>Selects a tenant for subsequent basket operations within the current policy.</summary>
    public static TenantFileStorage ForTenant(this IHybridFileStorage storage, int tenantId)
    {
        ArgumentNullException.ThrowIfNull(storage);
        ArgumentOutOfRangeException.ThrowIfNegative(tenantId);
        if (storage is HybridFileStorage hybrid) hybrid.CheckTenant(tenantId);
        return new TenantFileStorage(storage, tenantId);
    }
}
