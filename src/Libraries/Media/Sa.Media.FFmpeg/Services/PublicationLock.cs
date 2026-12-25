namespace Sa.Media.FFmpeg.Services;

/// <summary>Keys are absolute destination names. Only registry bookkeeping runs under the global lock.</summary>
internal sealed class PublicationLock : IDisposable
{
    internal static StringComparer Comparer { get; } = OperatingSystem.IsWindows()
        ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    private static readonly Lock Registry = new();
    private static readonly Dictionary<string, Entry> Entries = new(Comparer);
    private readonly string _path;
    private readonly Entry _entry;
    private bool _disposed;

    private PublicationLock(string path, Entry entry) => (_path, _entry) = (path, entry);

    internal static async Task<PublicationLock> AcquireAsync(string path, CancellationToken cancellationToken)
    {
        Entry entry;
        lock (Registry)
        {
            if (!Entries.TryGetValue(path, out var current))
            {
                current = new Entry();
                Entries.Add(path, current);
            }
            entry = current;
            entry.Users++;
        }

        try
        {
            await entry.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            return new PublicationLock(path, entry);
        }
        catch
        {
            Unregister(path, entry);
            throw;
        }
    }

    private static void Unregister(string path, Entry entry)
    {
        lock (Registry)
        {
            if (--entry.Users == 0) Entries.Remove(path);
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _entry.Gate.Release();
        Unregister(_path, _entry);
    }

    private sealed class Entry
    {
        internal SemaphoreSlim Gate { get; } = new(1, 1);
        internal int Users { get; set; }
    }
}
