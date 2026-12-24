namespace Sa.HybridFileStorage;

/// <summary>Independent privileges on one tenant.</summary>
[Flags]
public enum StoragePermissions
{
    /// <summary>No privileges.</summary>
    None = 0,
    /// <summary>Resolve paths, read content and inspect metadata.</summary>
    Read = 1,
    /// <summary>Upload or replace files.</summary>
    Write = 2,
    /// <summary>Delete files.</summary>
    Delete = 4,
    /// <summary>Enumerate folder contents.</summary>
    List = 8
}

/// <summary>Request builder. Each tenant must appear once. The factory snapshots it before authorization.</summary>
public sealed class AdminAccessRequest
{
    private const StoragePermissions Allowed = StoragePermissions.Read | StoragePermissions.Write
        | StoragePermissions.Delete | StoragePermissions.List;
    private readonly Dictionary<int, StoragePermissions> _grants = [];

    /// <summary>Adds the exact grant to request for this tenant.</summary>
    public AdminAccessRequest ForTenant(int tenantId, StoragePermissions permissions)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(tenantId);
        if (permissions == StoragePermissions.None || (permissions & ~Allowed) != 0)
            throw new ArgumentOutOfRangeException(nameof(permissions));
        lock (_grants)
        {
            if (!_grants.TryAdd(tenantId, permissions))
                throw new ArgumentException("Specify each tenant once.", nameof(tenantId));
        }
        return this;
    }

    internal Dictionary<int, StoragePermissions> Snapshot()
    {
        lock (_grants)
        {
            if (_grants.Count == 0) throw new InvalidOperationException("Request at least one tenant.");
            return new(_grants);
        }
    }
}

/// <summary>Application policy. Authorize all requested flags for this tenant and the current caller.</summary>
public interface IStorageAdminAuthorization
{
    /// <summary>False denies the entire access request.</summary>
    ValueTask<bool> AuthorizeAsync(int tenantId, StoragePermissions permissions, CancellationToken cancellationToken);
}

/// <summary>Outcome of an authorization check or storage operation.</summary>
public enum AdminAuditOutcome
{
    /// <summary>Authorization succeeded.</summary>
    Allowed,
    /// <summary>Authorization failed.</summary>
    Denied,
    /// <summary>Operation completed.</summary>
    Succeeded,
    /// <summary>Operation failed.</summary>
    Failed,
    /// <summary>Operation cancelled.</summary>
    Cancelled,
    /// <summary>Session closed.</summary>
    Revoked
}

/// <summary>Administrative audit record. SessionId correlates policy checks, operations and revocation.</summary>
public sealed record AdminAuditEvent(Guid SessionId, string Operation, AdminAuditOutcome Outcome,
    int? TenantId, StoragePermissions Permissions, string? Basket, string? Path)
{
    /// <summary>Set on the single closing event for an issued session.</summary>
    public AdminSessionEndReason? EndReason { get; init; }
}

/// <summary>Application audit sink. Record actor and time here. Implementations must be thread-safe and non-throwing.</summary>
public interface IStorageAdminAudit
{
    /// <summary>Records a decision or operation without retaining any stream or file content.</summary>
    void Record(AdminAuditEvent entry);
}

/// <summary>Scoped factory for explicitly authorized administrative sessions.</summary>
public interface IHybridFileStorageAdminFactory
{
    /// <summary>Checks every tenant separately. Dispose the returned session to revoke all its references.</summary>
    ValueTask<IHybridFileStorageAdmin> CreateAsync(AdminAccessRequest request, CancellationToken cancellationToken = default);
}
