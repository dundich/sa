namespace Sa.HybridFileStorage;

[System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1001",
    Justification = "End releases the timer and cancels the shared CTS. Active callbacks can still hold its token.")]
internal sealed partial class AccessSession(AccessFactory factory, AccessPlan grants,
    IStorageAudit audit, AccessRegistry registry)
{
    // Tokens are borrowed by provider callbacks. Cancel once and let the GC reclaim the source.
    private readonly CancellationTokenSource _stop = new();
    private ITimer? _timer;
    private long _start;
    private int _ended;
    internal AccessBudget Budget { get; } = new(grants);
    internal StorageAccessUsage Usage
    {
        get
        {
            TimeSpan? left = grants.Limits.Ttl - registry.Clock.GetElapsedTime(_start);
            if (left <= TimeSpan.Zero || (left.HasValue && Volatile.Read(ref _ended) != 0)) left = TimeSpan.Zero;
            return Budget.Snapshot(left);
        }
    }

    internal TimeProvider Clock => registry.Clock;
    internal CancellationToken StopToken => _stop.Token;
    internal Guid Id { get; } = Guid.NewGuid();
    internal DateTimeOffset? ExpiresAt { get; private set; }
    internal AccessFactory Owner => factory;
    internal bool Covers(int tenant, string basket) => grants.Rules.Any(r => r.TenantId == tenant && (r.Basket == null || r.Basket == basket));

    internal void Start()
    {
        _start = registry.Clock.GetTimestamp();
        if (grants.Limits.Ttl is { } ttl)
        {
            ExpiresAt = registry.Clock.GetUtcNow() + ttl;
            _timer = registry.Clock.CreateTimer(static state => ((AccessSession)(state ?? throw new InvalidOperationException("Missing callback state."))).Expire(),
                this, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        }
        try
        {
            registry.Register(this);
            EnsureActive();
            if (grants.Limits.Ttl is { } due && _timer?.Change(due, Timeout.InfiniteTimeSpan) != true)
                throw new InvalidOperationException("Cannot schedule access session expiry.");
            Record("open", StorageAuditOutcome.Succeeded);
            EnsureActive();
        }
        catch
        {
            End(AccessSessionEndReason.ScopeEnded);
            throw;
        }
    }

    private void Expire()
    {
        try
        {
            End(AccessSessionEndReason.Expired);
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
            return grants.Rules[0].TenantId;
        }
    }

    internal void EnsureActive()
    {
        if (registry.Clock.GetElapsedTime(_start) >= grants.Limits.Ttl)
            End(AccessSessionEndReason.Expired);
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _ended) != 0, this);
        factory.EnsureActive();
    }

    internal bool End(AccessSessionEndReason reason)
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
            Record("cancel-callback", StorageAuditOutcome.Failed);
        }
        audit.Record(new StorageAuditEvent(Id, "close", StorageAuditOutcome.Revoked, null,
            StoragePermissions.None, null, null)
        {
            EndReason = reason
        });
        return true;
    }

    internal long? FileLimit(FileId id) => grants.Match(id.TenantId, id.Basket, id.FileName)?.MaxFileBytes;

    internal bool Unfiltered(int tenant, string basket, string prefix)
    {
        var rule = grants.Match(tenant, basket, prefix);
        return rule is { MaxFileBytes: null, Extensions.Count: 0 } && rule.Permissions.HasFlag(StoragePermissions.List)
            && !grants.Rules.Any(r => r.TenantId == tenant && r.Basket == basket && r.Folder.Length > prefix.Length
                && r.Folder.StartsWith(prefix, StringComparison.Ordinal));
    }

    internal StorageAccessRule? ListingRule(FileId id, string prefix)
    {
        EnsureActive();
        var rule = grants.Match(id.TenantId, id.Basket, id.FileName);
        if (rule?.Allows(id.FileName, StoragePermissions.List) != true) return null;
        // An explicitly granted descendant must not reveal hidden ancestors in a broader listing.
        foreach (var ancestor in grants.Rules)
        {
            if (ancestor.TenantId == id.TenantId && ancestor.Basket == id.Basket && ancestor.Folder.Length > prefix.Length
                && id.FileName.StartsWith(ancestor.Folder, StringComparison.Ordinal)
                && !ancestor.Permissions.HasFlag(StoragePermissions.List))
            {
                return null;
            }
        }
        return rule;
    }

    internal StoragePermissions Demand(int tenantId, StoragePermissions permissions, string operation, string? basket = null, string? path = null)
    {
        EnsureActive();
        if (permissions == StoragePermissions.None && grants.Rules.Any(r => r.TenantId == tenantId))
            return StoragePermissions.None;
        if (basket != null && path != null && grants.Match(tenantId, basket, path) is { } rule && rule.Allows(path, permissions))
            return rule.Permissions;
        Record(operation, StorageAuditOutcome.Denied, tenantId, permissions, basket, path);
        throw new UnauthorizedAccessException("The session does not grant this operation for the selected tenant.");
    }

    internal void RecordAuthorization(StorageAccessRule rule, StorageAuditOutcome outcome)
        => audit.Record(new StorageAuditEvent(Id, "authorize", outcome, rule.TenantId, rule.Permissions, rule.Basket, rule.Folder)
        {
            Rule = rule,
            Limits = grants.Limits
        });

    internal void Record(string operation, StorageAuditOutcome outcome, int? tenant = null,
        StoragePermissions permissions = StoragePermissions.None, string? basket = null, string? path = null)
        => audit.Record(new StorageAuditEvent(Id, operation, outcome, tenant, permissions, basket, path));

    internal static StorageAuditOutcome Failure(Exception error) => error switch
    {
        OperationCanceledException => StorageAuditOutcome.Cancelled,
        UnauthorizedAccessException => StorageAuditOutcome.Denied,
        _ => StorageAuditOutcome.Failed
    };

    internal async Task<T> RunAsync<T>((string Name, bool Charge) action, int tenant, StoragePermissions permissions, string basket,
        string path, Func<CancellationToken, Task<T>> run, CancellationToken ct)
    {
        var operation = action.Name;
        var grant = Demand(tenant, permissions, operation, basket, path);
        if (permissions == StoragePermissions.Write && grant.HasFlag(StoragePermissions.CreateOnly))
            permissions = StoragePermissions.CreateOnly;
        T result;
        try
        {
            ct.ThrowIfCancellationRequested();
            if (action.Charge) Budget.StartOperation();
            result = await WithCancellationAsync(run, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Record(operation, Failure(ex), tenant, permissions, basket, path);
            throw;
        }
        // A declined native upload has no side effects. The stream path audits the actual write.
        if (result is not null || operation != "upload")
            Record(operation, StorageAuditOutcome.Succeeded, tenant, permissions, basket, path);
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
            if (result is Domain.StorageResult uploaded)
                result = (T)(object)(uploaded with { LocalPath = null, DownloadUrl = null });
            // The provider may finish after ignoring cancellation. Do not release its result
            // as a successful operation on a revoked session. Keep any committed destination.
            if (registry.Clock.GetElapsedTime(_start) >= grants.Limits.Ttl) End(AccessSessionEndReason.Expired);
            if (Volatile.Read(ref _ended) == 0) return result;
            var error = new OperationCanceledException(_stop.Token);
            if (result is Domain.StorageResult copy) error.Data["Destination"] = copy;
            if (result is TransferResult { Destination: { } transferred }) error.Data["Destination"] = transferred;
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
