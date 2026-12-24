using System.Collections.Concurrent;

namespace Sa.HybridFileStorage;

/// <summary>Why an administrative session stopped accepting operations.</summary>
public enum AdminSessionEndReason
{
    /// <summary>The owner disposed the session.</summary>
    Disposed,
    /// <summary>The configured lifetime elapsed.</summary>
    Expired,
    /// <summary>A trusted caller revoked the session.</summary>
    Revoked,
    /// <summary>The originating DI scope ended.</summary>
    ScopeEnded
}

/// <summary>Separate application authority for revoking a session. No file permission implies this right.</summary>
public interface IStorageAdminRevocationAuthorization
{
    /// <summary>Checks the current caller before any session lookup.</summary>
    ValueTask<bool> CanRevokeAsync(Guid sessionId, CancellationToken cancellationToken);
}

/// <summary>Revokes active sessions issued by the same root service provider.</summary>
public interface IHybridFileStorageAdminRevoker
{
    /// <summary>Returns true only for the first successful revocation. An unauthorized caller always gets an exception.</summary>
    ValueTask<bool> RevokeAsync(Guid sessionId, CancellationToken cancellationToken = default);
}

internal sealed class AdminRevoker(AdminRegistry registry, IStorageAdminRevocationAuthorization authorization,
    IStorageAdminAudit audit) : IHybridFileStorageAdminRevoker
{
    public async ValueTask<bool> RevokeAsync(Guid sessionId, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        bool allowed;
        try
        {
            allowed = await authorization.CanRevokeAsync(sessionId, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
        }
        catch (Exception ex)
        {
            Record(sessionId, AdminSession.Failure(ex));
            cancellationToken.ThrowIfCancellationRequested();
            throw;
        }
        Record(sessionId, allowed ? AdminAuditOutcome.Allowed : AdminAuditOutcome.Denied);
        if (!allowed) throw new UnauthorizedAccessException("Session revocation denied.");
        return registry.Revoke(sessionId);
    }

    private void Record(Guid id, AdminAuditOutcome outcome)
        => audit.Record(new AdminAuditEvent(id, "revoke", outcome, null, StoragePermissions.None, null, null));
}

internal sealed class AdminRegistry(TimeProvider clock, TimeSpan ttl)
{
    private readonly ConcurrentDictionary<Guid, AdminSession> _active = new();

    internal TimeProvider Clock => clock;
    internal TimeSpan Lifetime => ttl;

    internal void Register(AdminSession session)
    {
        if (!_active.TryAdd(session.Id, session)) throw new InvalidOperationException("Duplicate session ID.");
    }

    internal void Remove(Guid id) => _active.TryRemove(id, out _);

    internal bool Revoke(Guid id) => _active.TryGetValue(id, out var session) && session.End(AdminSessionEndReason.Revoked);

    internal void EndScope(AdminFactory owner)
    {
        foreach (var session in _active.Values)
        {
            if (session.Owner == owner) session.End(AdminSessionEndReason.ScopeEnded);
        }
    }
}
