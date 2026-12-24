namespace Sa.HybridFileStorage;

internal sealed class AccessFactory(IStorageAuthorization authorization, IStorageAudit audit,
    HybridRuntime runtime, AccessRegistry registry) : IStorageAccessFactory, IDisposable
{
    private int _disposed;

    public ValueTask<IStorageAccess> CreateAsync(StorageAccessRequest request, CancellationToken cancellationToken = default)
    {
        EnsureActive();
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();
        return CreateCoreAsync(request.Snapshot(registry.Lifetime), cancellationToken);
    }

    private async ValueTask<IStorageAccess> CreateCoreAsync(AccessPlan grants, CancellationToken ct)
    {
        var session = new AccessSession(this, grants, audit, registry);
        foreach (var rule in grants.Rules)
        {
            EnsureActive();
            ct.ThrowIfCancellationRequested();
            bool allowed;
            try
            {
                allowed = await authorization.AuthorizeAsync(rule, grants.Limits, ct).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
            }
            catch (Exception ex)
            {
                session.RecordAuthorization(rule, AccessSession.Failure(ex));
                ct.ThrowIfCancellationRequested();
                throw;
            }
            session.RecordAuthorization(rule, allowed ? StorageAuditOutcome.Allowed : StorageAuditOutcome.Denied);
            if (!allowed) throw new UnauthorizedAccessException("Storage access denied.");
        }
        EnsureActive();
        ct.ThrowIfCancellationRequested();
        session.Start();
        return new ScopedStorageAccess(runtime, session);
    }

    internal void EnsureActive() => ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0) registry.EndScope(this);
    }
}
