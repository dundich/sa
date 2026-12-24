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
    List = 8,
    /// <summary>Read and enumerate files.</summary>
    ReadOnly = Read | List,
    /// <summary>Atomically create a new file without replacing an existing file.</summary>
    CreateOnly = 16
}

/// <summary>Application policy. Authorize all requested flags for this tenant and the current caller.</summary>
public interface IStorageAuthorization
{
    /// <summary>False denies the entire access request.</summary>
    ValueTask<bool> AuthorizeAsync(StorageAccessRule rule, StorageAccessLimits limits, CancellationToken cancellationToken);
}

/// <summary>Outcome of an authorization check or storage operation.</summary>
public enum StorageAuditOutcome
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

/// <summary>Access audit record. SessionId correlates policy checks, operations and revocation.</summary>
public sealed record StorageAuditEvent(Guid SessionId, string Operation, StorageAuditOutcome Outcome,
    int? TenantId, StoragePermissions Permissions, string? Basket, string? Path)
{
    /// <summary>The full scope submitted to the policy on an authorization event.</summary>
    public StorageAccessRule? Rule { get; init; }
    /// <summary>Effective session limits on an authorization event.</summary>
    public StorageAccessLimits? Limits { get; init; }
    /// <summary>Set on the single closing event for an issued session.</summary>
    public AccessSessionEndReason? EndReason { get; init; }
}

/// <summary>Application audit sink. Record actor and time here. Implementations must be thread-safe and non-throwing.</summary>
public interface IStorageAudit
{
    /// <summary>Records a decision or operation without retaining any stream or file content.</summary>
    void Record(StorageAuditEvent entry);
}

/// <summary>Scoped factory for explicitly authorized access sessions.</summary>
public interface IStorageAccessFactory
{
    /// <summary>Checks every rule separately. Dispose the returned session to revoke all its references.</summary>
    ValueTask<IStorageAccess> CreateAsync(StorageAccessRequest request, CancellationToken cancellationToken = default);
}
