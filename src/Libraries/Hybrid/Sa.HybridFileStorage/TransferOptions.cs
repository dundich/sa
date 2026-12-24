using Sa.HybridFileStorage.Domain;
using System.Diagnostics;

namespace Sa.HybridFileStorage;

/// <summary>Policy for the exact destination key. Fail, Skip and Rename require atomic creation.</summary>
public enum ConflictPolicy
{
    /// <summary>Replace the destination.</summary>
    Overwrite,
    /// <summary>Fail if the key exists.</summary>
    Fail,
    /// <summary>Leave the source and existing destination untouched.</summary>
    Skip,
    /// <summary>On conflict retry once with a unique suffix.</summary>
    Rename
}

/// <summary>Common options for both references and explicit IDs.</summary>
public sealed record TransferOptions
{
    /// <summary>Maximum number of active transfers.</summary>
    public int MaxDegreeOfParallelism { get; init; } = 4;
    /// <summary>Maximum number of queued outcomes.</summary>
    public int BufferCapacity { get; init; } = 64;
    /// <summary>Policy for destination collisions.</summary>
    public ConflictPolicy ConflictPolicy { get; init; }
    /// <summary>Stop scheduling new files after the first error when false.</summary>
    public bool ContinueOnError { get; init; } = true;
    /// <summary>Require an atomic source move. Unsupported routes fail before writing.</summary>
    public bool RequireUnchangedSource { get; init; }
    /// <summary>Optional timeout for one file.</summary>
    public TimeSpan? OperationTimeout { get; init; }
    /// <summary>Progress for the entire transfer.</summary>
    public IProgress<TransferProgress>? Progress { get; init; }
    /// <summary>Minimum interval between intermediate notifications.</summary>
    public TimeSpan ProgressInterval { get; init; } = TimeSpan.FromMilliseconds(250);

    internal void Validate()
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(MaxDegreeOfParallelism);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(BufferCapacity);
        ArgumentOutOfRangeException.ThrowIfLessThan(ProgressInterval, TimeSpan.Zero);
        if (!Enum.IsDefined(ConflictPolicy)) throw new ArgumentOutOfRangeException(nameof(ConflictPolicy));
        if (OperationTimeout is { } timeout && (timeout <= TimeSpan.Zero || timeout.TotalMilliseconds > uint.MaxValue - 1))
            throw new ArgumentOutOfRangeException(nameof(OperationTimeout));
    }
}

/// <summary>Aggregate progress. Unknown totals, percentage and ETA are null while streaming.</summary>
public sealed record TransferProgress(FileId? CurrentFile, long? TotalFiles, long CompletedFiles,
    long? TotalBytes, long TransferredBytes, double? Percent, double BytesPerSecond)
{
    /// <summary>Estimated remaining time when enough information is available.</summary>
    public TimeSpan? Remaining { get; init; }
}

/// <summary>One outcome. A skipped item has no committed destination. Single-file methods throw on failure.</summary>
public sealed record TransferResult(FileId FileId, StorageResult? Destination, long BytesTransferred,
    bool SourceDeleted = false, bool Skipped = false, Exception? Error = null);

/// <summary>Final accounting. Skipped includes unstarted files when the total is known.</summary>
public sealed record BatchSummary(long? Total, long Processed, long Succeeded, long Failed, long Skipped,
    long BytesTransferred, TimeSpan Duration);

internal sealed class TransferMeter(TransferOptions options, long? total)
{
    private readonly Lock _gate = new();
    private readonly Stopwatch _watch = Stopwatch.StartNew();
    private long _completed;
    private long _bytes;
    private long? _size;
    private TimeSpan? _last;

    internal void Start(FileId id, long? size)
    {
        lock (_gate)
        {
            if (total == 1) _size = size;
            Report(id, false);
        }
    }

    internal void Add(FileId id, long delta)
    {
        lock (_gate)
        {
            _bytes += delta;
            Report(id, false);
        }
    }

    internal void Complete(FileId id)
    {
        lock (_gate)
        {
            _completed++;
            Report(id, _completed == total);
        }
    }

    internal void Finish()
    {
        lock (_gate)
        {
            if (_completed != total) Report(null, true);
        }
    }

    private void Report(FileId? id, bool final)
    {
        var elapsed = _watch.Elapsed;
        if (options.Progress == null || (!final && elapsed - _last < options.ProgressInterval)) return;
        _last = elapsed;
        double? percent = _size > 0 ? Math.Min(99, 100d * _bytes / _size.Value)
            : total > 0 ? 100d * _completed / total : null;
        if (final && (_completed == total || total == null)) percent = 100;
        double rate = _bytes / Math.Max(0.001, elapsed.TotalSeconds);
        double? seconds = percent > 0 ? elapsed.TotalSeconds * (100 - percent) / percent : null;
        options.Progress.Report(new(id, total, _completed, _size, _bytes, percent, rate)
        {
            Remaining = seconds < TimeSpan.MaxValue.TotalSeconds ? TimeSpan.FromSeconds(seconds.Value) : null
        });
    }
}
