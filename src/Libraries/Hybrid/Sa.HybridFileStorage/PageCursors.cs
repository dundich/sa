namespace Sa.HybridFileStorage;

internal sealed record PageScope(int Tenant, string Basket, string Prefix, FolderQuery Query);

// Each facade has a private, bounded set of single-consumer cursors. No client-supplied
// position is trusted. The suspended provider retains its native position and page remainder.
internal sealed class PageCursors(AccessSession? access)
{
    private static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(2);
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
            if (_pending.Count >= 128) throw new InvalidOperationException("Too many pending folder cursors.");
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
                || _clock.GetElapsedTime(found.Started) >= Lifetime)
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
            await Task.Delay(Lifetime, _clock, ticket.Stop.Token).ConfigureAwait(false);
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
        using var registration = ct.UnsafeRegister(static state => ((CancellationTokenSource)state!).Cancel(), _stop);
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
