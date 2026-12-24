using System.Collections.Concurrent;

namespace Sa.HybridFileStorage;

/// <summary>Why an access session stopped accepting operations.</summary>
public enum AccessSessionEndReason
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
public interface IStorageAccessRevocationAuthorization
{
    /// <summary>Checks the current caller before any session lookup.</summary>
    ValueTask<bool> CanRevokeAsync(Guid sessionId, CancellationToken cancellationToken);
}

/// <summary>Revokes active sessions issued by the same root service provider.</summary>
public interface IStorageAccessRevoker
{
    /// <summary>Returns true only for the first successful revocation. An unauthorized caller always gets an exception.</summary>
    ValueTask<bool> RevokeAsync(Guid sessionId, CancellationToken cancellationToken = default);
}

internal sealed class AccessRevoker(AccessRegistry registry, IStorageAccessRevocationAuthorization authorization,
    IStorageAudit audit) : IStorageAccessRevoker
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
            Record(sessionId, AccessSession.Failure(ex));
            cancellationToken.ThrowIfCancellationRequested();
            throw;
        }
        Record(sessionId, allowed ? StorageAuditOutcome.Allowed : StorageAuditOutcome.Denied);
        if (!allowed) throw new UnauthorizedAccessException("Session revocation denied.");
        return registry.Revoke(sessionId);
    }

    private void Record(Guid id, StorageAuditOutcome outcome)
        => audit.Record(new StorageAuditEvent(id, "revoke", outcome, null, StoragePermissions.None, null, null));
}

internal sealed class AccessRegistry(TimeProvider clock, TimeSpan? ttl)
{
    private readonly ConcurrentDictionary<Guid, AccessSession> _active = new();

    internal TimeProvider Clock => clock;
    internal TimeSpan? Lifetime => ttl;

    internal void Register(AccessSession session)
    {
        if (!_active.TryAdd(session.Id, session)) throw new InvalidOperationException("Duplicate session ID.");
    }

    internal void Remove(Guid id) => _active.TryRemove(id, out _);

    internal bool Revoke(Guid id) => _active.TryGetValue(id, out var session) && session.End(AccessSessionEndReason.Revoked);

    internal void RevokeTenant(int tenant, string basket)
    {
        foreach (var session in _active.Values)
            if (session.Covers(tenant, basket)) session.End(AccessSessionEndReason.Revoked);
    }

    internal void EndScope(AccessFactory owner)
    {
        foreach (var session in _active.Values)
        {
            if (session.Owner == owner) session.End(AccessSessionEndReason.ScopeEnded);
        }
    }
}
