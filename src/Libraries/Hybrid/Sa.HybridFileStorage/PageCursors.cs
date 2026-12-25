namespace Sa.HybridFileStorage;

internal sealed record PageScope(int Tenant, string Basket, string Prefix, FolderQuery Query);

// Each facade has a private, bounded set of single-consumer cursors. No client-supplied
// position is trusted. The suspended provider retains its native position and page remainder.
internal sealed class PageCursors(AccessSession? access, CursorOptions settings)
{
    internal void Validate(FolderQuery query)
    {
        if (query.PageSize > settings.MaxPageSize) throw new ArgumentOutOfRangeException(nameof(query), "Page size exceeds the configured maximum.");
    }

    internal ValueTask ReleaseAsync(string token, int tenant, string basket, string prefix)
    {
        PageScope scope;
        lock (_pending)
        {
            if (!_pending.TryGetValue(token, out var ticket)) throw new InvalidOperationException("Unknown continuation.");
            scope = new(tenant, basket, prefix, ticket.Reader.Scope.Query);
        }
        return Take(token, scope).DisposeAsync();
    }

    private readonly Dictionary<string, Ticket> _pending = new(StringComparer.Ordinal);
    private readonly TimeProvider _clock = access?.Clock ?? TimeProvider.System;

    private sealed record Ticket(PageReader Reader, long Started, CancellationTokenSource Stop)
    {
        internal Task Cleanup { get; set; } = Task.CompletedTask;
    }

    internal string Park(PageReader reader)
    {
        access?.EnsureActive();
        string token = Guid.NewGuid().ToString("N");
        lock (_pending)
        {
            if (_pending.Count >= settings.MaxPending) throw new InvalidOperationException("Too many pending folder cursors.");
            var stop = CancellationTokenSource.CreateLinkedTokenSource(access?.StopToken ?? CancellationToken.None);
            var ticket = new Ticket(reader, _clock.GetTimestamp(), stop);
            _pending.Add(token, ticket);
            ticket.Cleanup = ExpireAsync(token, ticket);
        }
        return token;
    }

    internal PageReader Take(string token, PageScope scope)
    {
        Ticket ticket;
        lock (_pending)
        {
            if (!_pending.TryGetValue(token, out var found) || found.Reader.Scope != scope
                || _clock.GetElapsedTime(found.Started) >= settings.IdleTimeout)
            {
                throw new InvalidOperationException("Invalid, expired or consumed folder continuation.");
            }
            ticket = found;
            _pending.Remove(token);
        }
        ticket.Stop.Cancel();
        ticket.Stop.Dispose();
        return ticket.Reader;
    }

    private async Task ExpireAsync(string token, Ticket ticket)
    {
        try
        {
            await Task.Delay(settings.IdleTimeout, _clock, ticket.Stop.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ticket.Stop.IsCancellationRequested)
        {
            // Either the reader was taken or its access session ended.
        }
        lock (_pending)
        {
            if (!_pending.Remove(token)) return;
        }
        ticket.Stop.Dispose();
        try
        {
            await ticket.Reader.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Trace.TraceError("Folder cursor cleanup failed: {0}", ex);
        }
    }
}

internal sealed class PageReader : IAsyncDisposable
{
    private readonly CancellationTokenSource _stop = new();
    private readonly IAsyncEnumerator<StorageEntry> _iterator;
    private readonly int? _total;
    private StorageEntry? _next;
    private int _offset;

    internal PageReader(PageScope scope, IAsyncEnumerable<StorageEntry> entries, int? total)
    {
        Scope = scope;
        _iterator = entries.GetAsyncEnumerator(_stop.Token);
        _total = total;
        _offset = scope.Query.Offset;
    }

    internal PageScope Scope { get; }

    internal async Task<FolderPage?> ReadAsync(CancellationToken ct)
    {
        using var registration = ct.UnsafeRegister(static state => ((CancellationTokenSource)(state ?? throw new InvalidOperationException("Missing callback state."))).Cancel(), _stop);
        List<StorageEntry> page = [];
        if (_next != null) page.Add(_next);
        _next = null;
        try
        {
            while (await _iterator.MoveNextAsync().ConfigureAwait(false))
            {
                ct.ThrowIfCancellationRequested();
                if (page.Count == Scope.Query.PageSize)
                {
                    _next = _iterator.Current;
                    break;
                }
                page.Add(_iterator.Current);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            ct.ThrowIfCancellationRequested();
            throw;
        }
        ct.ThrowIfCancellationRequested();
        if (page.Count == 0 && _total == null) return null;
        _offset = checked(_offset + page.Count);
        return new(page.AsReadOnly(), _next == null ? null : _offset, _total);
    }

    public ValueTask DisposeAsync() => _iterator.DisposeAsync();
}

/// <summary>Local limits for pending folder cursors.</summary>
public sealed record CursorOptions
{
    /// <summary>Maximum idle cursors per facade.</summary>
    public int MaxPending { get; init; } = 128;
    /// <summary>Maximum time between page reads.</summary>
    public TimeSpan IdleTimeout { get; init; } = TimeSpan.FromMinutes(2);
    /// <summary>Upper bound on a requested page size.</summary>
    public int MaxPageSize { get; init; } = 1000;

    internal void Validate()
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(MaxPending);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(MaxPageSize);
        if (IdleTimeout <= TimeSpan.Zero || IdleTimeout.TotalMilliseconds > uint.MaxValue - 1)
            throw new ArgumentOutOfRangeException(nameof(IdleTimeout));
    }
}

/// <summary>Local continuation policy for the built-in Hybrid registration.</summary>
public static class CursorConfiguration
{
    /// <summary>Set limits for parked folder pages.</summary>
    public static IHybridFileStorageConfiguration ConfigureCursors(this IHybridFileStorageConfiguration configuration, CursorOptions options)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        if (configuration is not HybridStorageBuilder builder) throw new NotSupportedException("Use AddSaHybridFileStorage to configure cursors.");
        return builder.ConfigureCursors(options);
    }
}
