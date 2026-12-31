namespace Sa.Data.TempFolder;

/// <summary>One scanner walks at a time, but publications and deletes can invalidate a walk in progress.</summary>
internal sealed class VolumeCache
{
    internal const string RootFiles = " root";
    private readonly Lock _gate = new();
    private readonly Dictionary<string, CachedFolder> _entries = new(
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
    private long _generation;

    internal bool TryGet(string key, DateTime stamp, out long size, out long generation)
    {
        lock (_gate)
        {
            generation = _generation;
            if (_entries.TryGetValue(key, out var cached) && cached.Stamp == stamp)
            {
                size = cached.Size;
                return true;
            }
            size = 0;
            return false;
        }
    }

    internal void Store(string key, DateTime stamp, long size, long generation)
    {
        lock (_gate)
        {
            // An invalidation raced this measurement. Do not restore a stale size even
            // if a deep change left the top-level directory timestamp untouched.
            if (_generation == generation) _entries[key] = new CachedFolder(stamp, size);
        }
    }

    internal void Invalidate(string key)
    {
        lock (_gate)
        {
            _generation++;
            _entries.Remove(key);
        }
    }

    internal void Prune(HashSet<string> seenFolders)
    {
        lock (_gate)
        {
            var stale = _entries.Keys.Where(key => key != RootFiles && !seenFolders.Contains(key)).ToList();
            foreach (var key in stale) _entries.Remove(key);
        }
    }

    private readonly record struct CachedFolder(DateTime Stamp, long Size);
}
