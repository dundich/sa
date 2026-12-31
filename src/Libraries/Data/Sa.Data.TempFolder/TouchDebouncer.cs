using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Sa.Data.TempFolder;

/// <summary>
/// Persist the first access immediately so an old ancestor cannot expire on a restart.
/// Coalesce subsequent accesses and flush outstanding markers on orderly shutdown.
/// </summary>
internal sealed partial class TouchDebouncer : IDisposable
{
    private readonly ILogger _logger;
    private readonly TimeProvider _timeProvider;
    private readonly CleanupGate _cleanupGate;
    private readonly string _rootPath;
    private readonly TimeSpan _delay;
    private readonly Lock _gate = new();
    private readonly Dictionary<string, Entry> _entries = new(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
    private bool _disposed;

    public TouchDebouncer(
        CleanupGate cleanupGate, string rootPath, TimeSpan delay, TimeProvider? timeProvider = null, ILogger? logger = null)
    {
        ArgumentNullException.ThrowIfNull(cleanupGate);

        _logger = logger ?? NullLogger.Instance;
        _cleanupGate = cleanupGate;
        _timeProvider = timeProvider ?? TimeProvider.System;

        // Trimmed, so the upward walk recognises its stop even when the configured root kept a
        // trailing separator — while a drive/filesystem root ("C:\", "/") keeps its separator
        // (TrimEnd would have turned "C:\" into the relative-looking "C:").
        _rootPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(rootPath));

        _delay = delay;
    }

    /// <summary>The normalised root the upward walk stops at — exposed so the drive/filesystem
    /// root case (<c>"C:\"</c>, <c>"/"</c>) can be asserted.</summary>
    internal string NormalisedRootPath => _rootPath;

    public void Request(string absoluteFolderPath)
    {
        ArgumentNullException.ThrowIfNull(absoluteFolderPath);

        if (_delay == TimeSpan.Zero || Schedule(absoluteFolderPath))
            Touch(absoluteFolderPath);
    }

    // True means that the caller must write the marker under its existing activity lease.
    private bool Schedule(string path)
    {
        ITimer? previous;
        bool immediate;
        Exception? failure = null;
        lock (_gate)
        {
            // An operation admitted before shutdown may finish after the timer queue closed.
            if (_disposed) return true;

            immediate = !_entries.TryGetValue(path, out var entry);
            entry ??= new Entry();
            previous = entry.Timer;
            var generation = ++entry.Generation;
            _entries[path] = entry;
            try
            {
                entry.Timer = _timeProvider.CreateTimer(
                    static state =>
                    {
                        var (owner, folder, pending, version) = ((TouchDebouncer, string, Entry, long))(state ?? throw new InvalidOperationException("Missing callback state."));
                        owner.Fire(folder, pending, version);
                    },
                    (this, path, entry, generation), _delay, Timeout.InfiniteTimeSpan);
            }
            catch (Exception ex)
            {
                _entries.Remove(path);
                failure = ex;
                immediate = true;
            }
        }

        StopTimer(previous, path);
        if (failure is not null) ReportFailure(failure, path);
        return immediate;
    }

    private void StopTimer(ITimer? timer, string path)
    {
        try
        {
            timer?.Dispose();
        }
        catch (Exception ex)
        {
            ReportFailure(ex, path);
        }
    }

    private void ReportFailure(Exception error, string path)
    {
        try
        {
            Log.MarkerFailure(_logger, error, path);
        }
        catch (Exception)
        {
            // Diagnostics must not turn a completed rename into a failed transfer.
        }
    }

    private static partial class Log
    {
        [LoggerMessage(EventId = 3401, Level = LogLevel.Warning, Message = "Activity marker maintenance failed for {Path}.")]
        public static partial void MarkerFailure(ILogger logger, Exception exception, string path);
    }

    private void Fire(string path, Entry entry, long generation)
    {
        ITimer? fired;

        lock (_gate)
        {
            if (_disposed || entry.Generation != generation || !_entries.TryGetValue(path, out var current) || current != entry)
            {
                return;
            }

            fired = entry.Timer;
            entry.Timer = null;
        }

        StopTimer(fired, path);
        _ = TouchWhenIdleAsync(path, entry, generation);
    }

    private async Task TouchWhenIdleAsync(string path, Entry entry, long generation)
    {
        try
        {
            // The walk excludes cleanup (it enters the shared activity side, cancelling a running
            // pass), so the pending entry below cannot be observed cleared mid-pass.
            using var lease = await _cleanupGate.EnterActivityAsync(CancellationToken.None).ConfigureAwait(false);

            lock (_gate)
            {
                if (_disposed || entry.Generation != generation)
                {
                    return; // superseded while waiting — the newer timer carries the touch
                }
            }

            // Outside the lock: the touch may block briefly on the file system.
            Touch(path);

            lock (_gate)
            {
                if (!_disposed && entry.Generation == generation)
                    _entries.Remove(path);
            }
        }
        catch (ObjectDisposedException)
        {
            // Dispose flushes the pending entries after closing the activity gate.
        }
        catch (Exception ex)
        {
            ReportFailure(ex, path);
        }
    }

    /// <summary>
    /// Whether a debounced touch is still pending for <paramref name="absoluteFolderPath"/>
    /// itself or anything under it — i.e. that subtree was just written to and its activity
    /// markers have not landed yet. A cleanup pass skips such a folder: deleting it would take
    /// the fresh file with it.
    /// </summary>
    public bool HasPendingWithin(string absoluteFolderPath)
    {
        ArgumentNullException.ThrowIfNull(absoluteFolderPath);

        lock (_gate)
        {
            if (_disposed)
            {
                return false;
            }

            foreach (var candidate in _entries.Keys)
            {
                if (PathGuard.IsInside(absoluteFolderPath, candidate))
                {
                    return true;
                }
            }

            return false;
        }
    }

    private void Touch(string path)
    {
        try
        {
            // A delayed marker may outlive the original directory.
            PathGuard.AssertNoSymlinkComponents(_rootPath, path);
            var stamp = _timeProvider.GetUtcNow().UtcDateTime;
            var current = path;
            while (current is not null && !string.Equals(current, _rootPath, PathGuard.PathComparison))
            {
                try
                {
                    Directory.SetLastWriteTimeUtc(current, stamp);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // A missing child must not prevent a refresh of its ancestors.
                    ReportFailure(ex, current);
                }
                current = Path.GetDirectoryName(current);
            }
        }
        catch (Exception ex)
        {
            ReportFailure(ex, path);
        }
    }

    public void Dispose()
    {
        KeyValuePair<string, Entry>[] pending;
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            pending = [.. _entries];
            _entries.Clear();
        }

        foreach (var (path, entry) in pending)
        {
            StopTimer(entry.Timer, path);
            Touch(path);
        }
    }

    /// <summary>Per-folder timer slot; <see cref="Generation"/> invalidates superseded callbacks.</summary>
    private sealed class Entry
    {
        public ITimer? Timer;
        public long Generation;
    }
}
