namespace Sa.HybridFileStorage;

internal sealed class AdminFactory(IStorageAdminAuthorization authorization, IStorageAdminAudit audit,
    HybridRuntime runtime, AdminRegistry registry) : IHybridFileStorageAdminFactory, IDisposable
{
    private int _disposed;

    public ValueTask<IHybridFileStorageAdmin> CreateAsync(AdminAccessRequest request, CancellationToken cancellationToken = default)
    {
        EnsureActive();
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();
        return CreateCoreAsync(request.Snapshot(), cancellationToken);
    }

    private async ValueTask<IHybridFileStorageAdmin> CreateCoreAsync(Dictionary<int, StoragePermissions> grants, CancellationToken ct)
    {
        var session = new AdminSession(this, grants, audit, registry);
        foreach (var (tenant, permissions) in grants)
        {
            EnsureActive();
            ct.ThrowIfCancellationRequested();
            bool allowed;
            try
            {
                allowed = await authorization.AuthorizeAsync(tenant, permissions, ct).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
            }
            catch (Exception ex)
            {
                session.Record("authorize", AdminSession.Failure(ex), tenant, permissions);
                ct.ThrowIfCancellationRequested();
                throw;
            }
            session.Record("authorize", allowed ? AdminAuditOutcome.Allowed : AdminAuditOutcome.Denied, tenant, permissions);
            if (!allowed) throw new UnauthorizedAccessException("Administrative access denied.");
        }
        EnsureActive();
        ct.ThrowIfCancellationRequested();
        session.Start();
        return new HybridFileStorageAdmin(runtime, session);
    }

    internal void EnsureActive() => ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0) registry.EndScope(this);
    }
}
