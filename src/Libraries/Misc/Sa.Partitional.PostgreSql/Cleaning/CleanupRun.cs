using System.Diagnostics;

namespace Sa.Partitional.PostgreSql.Cleaning;

internal sealed class CleanupRun(PartitionCleanupSettings settings, bool planning)
{
    private readonly Stopwatch _timer = Stopwatch.StartNew();
    private int _dropped;
    private int _archived;
    private int _blocked;
    private int _skipped;
    private long _freed;
    private long _bytes;
    private bool _limited;
    internal bool Planning => planning;
    internal ArchiveCollisionMode Collision { get; init; } = settings.ArchiveCollisionMode;
    internal bool Finished
    {
        get
        {
            if (_dropped + _archived >= settings.MaxPartitionsPerRun)
            {
                _limited = true;
                return true;
            }
            return TimedOut;
        }
    }
    internal int Failed { get; set; }
    internal PartitionCleanupResult Report => new(_dropped, _archived, _blocked, _skipped, Failed, _limited, _freed, _timer.Elapsed);

    internal bool TimedOut
    {
        get
        {
            if (settings.MaxRunDuration is not { } duration || _timer.Elapsed < duration) return false;
            _limited = true;
            return true;
        }
    }

    internal string? Limit(long? bytes)
    {
        if (_dropped + _archived >= settings.MaxPartitionsPerRun) return "partition_limit";
        if (settings.MaxBytesPerRun is not { } max) return null;
        if (bytes == null) return "size_unknown";
        return bytes > max - _bytes ? "byte_limit" : null;
    }

    internal void Record(PartitionCleanupItem item)
    {
        long size = item.Bytes ?? 0;
        switch (item.Action)
        {
            case PartitionCleanupAction.Drop:
                _dropped++;
                _freed += size;
                _bytes += size;
                break;
            case PartitionCleanupAction.Archive:
                _archived++;
                _bytes += size;
                break;
            case PartitionCleanupAction.Blocked:
                _blocked++;
                break;
            default:
                _skipped++;
                _limited |= item.Reason is "partition_limit" or "byte_limit" or "size_unknown";
                break;
        }
    }
}
