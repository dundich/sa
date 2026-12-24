namespace Sa.HybridFileStorage;

[System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1001",
    Justification = "End releases the timer and cancels the shared CTS. Active callbacks can still hold its token.")]
internal sealed class AdminSession(AdminFactory factory, Dictionary<int, StoragePermissions> grants,
    IStorageAdminAudit audit, AdminRegistry registry)
{
    // Tokens are borrowed by provider callbacks. Cancel once and let the GC reclaim the source.
    private readonly CancellationTokenSource _stop = new();
    private ITimer? _timer;
    private long _start;
    private int _ended;

    internal Guid Id { get; } = Guid.NewGuid();
    internal DateTimeOffset ExpiresAt { get; private set; }
    internal AdminFactory Owner => factory;

    internal void Start()
    {
        _start = registry.Clock.GetTimestamp();
        ExpiresAt = registry.Clock.GetUtcNow() + registry.Lifetime;
        _timer = registry.Clock.CreateTimer(static state => ((AdminSession)state!).Expire(),
            this, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        try
        {
            registry.Register(this);
            EnsureActive();
            if (!_timer.Change(registry.Lifetime, Timeout.InfiniteTimeSpan))
                throw new InvalidOperationException("Cannot schedule administrative session expiry.");
            Record("open", AdminAuditOutcome.Succeeded);
            EnsureActive();
        }
        catch
        {
            End(AdminSessionEndReason.ScopeEnded);
            throw;
        }
    }

    private void Expire()
    {
        try
        {
            End(AdminSessionEndReason.Expired);
        }
        catch (Exception error)
        {
            // A broken application audit sink must not crash the process on a timer thread.
            System.Diagnostics.Trace.TraceError("Session expiry failed for {0}: {1}", Id, error);
        }
    }

    internal int DefaultTenant
    {
        get
        {
            EnsureActive();
            return grants.Keys.First();
        }
    }

    internal void EnsureActive()
    {
        if (registry.Clock.GetElapsedTime(_start) >= registry.Lifetime)
            End(AdminSessionEndReason.Expired);
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _ended) != 0, this);
        factory.EnsureActive();
    }

    internal bool End(AdminSessionEndReason reason)
    {
        if (Interlocked.Exchange(ref _ended, 1) != 0) return false;
        registry.Remove(Id);
        _timer?.Dispose();
        try
        {
            _stop.Cancel();
        }
        catch (AggregateException)
        {
            // A faulty cancellation callback cannot prevent the remaining sessions from closing.
            Record("cancel-callback", AdminAuditOutcome.Failed);
        }
        audit.Record(new AdminAuditEvent(Id, "close", AdminAuditOutcome.Revoked, null,
            StoragePermissions.None, null, null)
        {
            EndReason = reason
        });
        return true;
    }

    internal void Demand(int tenantId, StoragePermissions permissions, string operation, string? basket = null, string? path = null)
    {
        EnsureActive();
        if (grants.TryGetValue(tenantId, out var granted) && (granted & permissions) == permissions) return;
        Record(operation, AdminAuditOutcome.Denied, tenantId, permissions, basket, path);
        throw new UnauthorizedAccessException("The session does not grant this operation for the selected tenant.");
    }

    internal void Record(string operation, AdminAuditOutcome outcome, int? tenant = null,
        StoragePermissions permissions = StoragePermissions.None, string? basket = null, string? path = null)
        => audit.Record(new AdminAuditEvent(Id, operation, outcome, tenant, permissions, basket, path));

    internal static AdminAuditOutcome Failure(Exception error) => error switch
    {
        OperationCanceledException => AdminAuditOutcome.Cancelled,
        UnauthorizedAccessException => AdminAuditOutcome.Denied,
        _ => AdminAuditOutcome.Failed
    };

    internal async Task<T> RunAsync<T>(string operation, int tenant, StoragePermissions permissions, string basket,
        string path, Func<CancellationToken, Task<T>> run, CancellationToken ct)
    {
        Demand(tenant, permissions, operation, basket, path);
        T result;
        try
        {
            result = await WithCancellationAsync(run, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Record(operation, Failure(ex), tenant, permissions, basket, path);
            throw;
        }
        Record(operation, AdminAuditOutcome.Succeeded, tenant, permissions, basket, path);
        return result;
    }

    internal async Task<T> WithCancellationAsync<T>(Func<CancellationToken, Task<T>> run, CancellationToken ct)
    {
        EnsureActive();
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token, ct);
        try
        {
            linked.Token.ThrowIfCancellationRequested();
            var result = await run(linked.Token).ConfigureAwait(false);
            // The provider may finish after ignoring cancellation. Do not release its result
            // as a successful operation on a revoked session. Keep any committed destination.
            if (registry.Clock.GetElapsedTime(_start) >= registry.Lifetime) End(AdminSessionEndReason.Expired);
            if (Volatile.Read(ref _ended) == 0) return result;
            var error = new OperationCanceledException(_stop.Token);
            if (result is Domain.StorageResult copy) error.Data["Destination"] = copy;
            if (result is FileMoveResult move) error.Data["Destination"] = move.Destination;
            throw error;
        }
        catch (OperationCanceledException ex) when (ct.IsCancellationRequested)
        {
            var cancelled = new OperationCanceledException(ex.Message, ex, ct);
            if (ex.Data["Destination"] is { } destination) cancelled.Data["Destination"] = destination;
            throw cancelled;
        }
    }
}
