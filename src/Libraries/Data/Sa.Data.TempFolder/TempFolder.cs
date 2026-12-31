using Microsoft.Extensions.Logging;
using Sa.Data.TempFolder.Cleanup;
using Sa.Data.TempFolder.Naming;

namespace Sa.Data.TempFolder;

/// <summary>
/// Default <see cref="ITempFolder"/>: path-guarded file operations under one root, debounced
/// activity marking, age-based cleanup with retries (yielding to in-flight writes via
/// <see cref="CleanupGate"/>), and an optional low-priority volume scan.
/// One instance per registration; constructed by <c>AddSaTempFolder</c>'s keyed
/// factory from the registration's options snapshot and strategies.
/// </summary>
internal sealed partial class TempFolder : ITempFolderTransfers
{
    private const int CopyBufferSize = 81920;

    private readonly TempFolderOptions _options;
    private readonly ICleanupStrategy _cleanupStrategy;
    private readonly IFolderNameStrategy _namingStrategy;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger _logger;
    private readonly CleanupGate _cleanupGate = new();
    private readonly TouchDebouncer _debouncer;
    private readonly VolumeScanner _volumeScanner;
    private readonly FreeSpaceMonitor _freeSpaceMonitor;
    private volatile bool _disposed;

    public TempFolder(
        string name,
        TempFolderOptions options,
        ICleanupStrategy cleanupStrategy,
        IFolderNameStrategy namingStrategy,
        ILogger logger,
        TimeProvider? timeProvider = null)
    {
        Name = name;
        _options = options;
        _cleanupStrategy = cleanupStrategy;
        _namingStrategy = namingStrategy;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _logger = logger;
        RootPath = Path.GetFullPath(options.RootPath);

        _debouncer = new TouchDebouncer(_cleanupGate, RootPath, options.TouchDebounce, _timeProvider);
        _volumeScanner = new VolumeScanner(name, RootPath, logger);
        _freeSpaceMonitor = new FreeSpaceMonitor(name, RootPath, logger);
    }

    /// <inheritdoc />
    public string Name { get; }

    /// <inheritdoc />
    public string RootPath { get; }

    /// <summary>
    /// Runs the low-priority volume measurement for this instance — used by the background service
    /// for the independent <see cref="TempFolderOptions.VolumeScanInterval"/> loop.
    /// </summary>
    internal Task<long> ScanVolumeAsync(CancellationToken cancellationToken)
        => _volumeScanner.ScanAsync(_options, cancellationToken);

    /// <summary>Whether a volume measurement is configured to run at all.</summary>
    internal bool ShouldTrackVolume()
        => _options.TrackVolume && _options.MaxTotalSize > 0;

    /// <summary>Whether the background service should run the independent volume-scan loop.</summary>
    internal bool HasPeriodicVolumeScan()
        => ShouldTrackVolume() && _options.VolumeScanInterval > TimeSpan.Zero;

    /// <summary>
    /// Runs one free-space check for this instance — used by the background service for the
    /// <see cref="TempFolderOptions.FreeSpaceCheckInterval"/> loop.
    /// </summary>
    internal long CheckFreeSpace()
        => _freeSpaceMonitor.Check(_options);

    /// <summary>Whether the background service should run the free-space check loop at all.</summary>
    internal bool HasFreeSpaceCheck()
        => _options.MinFreeSpace > 0;

    /// <summary>Options snapshot this instance was constructed with (reloads do not rebind it).</summary>
    internal TempFolderOptions OptionsSnapshot => _options;

    /// <summary>
    /// Schedules the debounced refresh of the activity markers of <paramref name="absoluteFilePath"/>'s
    /// directory chain — the file's own directory and every ancestor up to (excluding) the root.
    /// A file lying directly in the root has no aging parent, so nothing is scheduled. Shared by
    /// writes (<see cref="WriteCoreAsync"/>) and reads (<see cref="ReadAsync"/>).
    /// </summary>
    private void RequestActivity(string absoluteFilePath)
    {
        if (!_options.ReadOnly && PathGuard.TopSegment(RootPath, absoluteFilePath) is not null)
        {
            _debouncer.Request(Path.GetDirectoryName(absoluteFilePath) ?? throw new IOException("Missing parent directory."));
        }
    }

    private void ThrowIfReadOnly(string operation)
    {
        if (_options.ReadOnly)
        {
            throw new InvalidOperationException(
                $"Temp folder '{Name}' is read-only; {operation} is not allowed.");
        }
    }

    private void ThrowIfDisposed()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _cleanupGate.Dispose();
        _debouncer.Dispose();
        _volumeScanner.Dispose();
    }

    private static partial class Log
    {
        [LoggerMessage(EventId = 3001, Level = LogLevel.Debug, Message = "Temp folder '{Name}': read of '{Path}' found no file.")]
        public static partial void ReadNoFile(ILogger logger, Exception exception, string name, string path);

        [LoggerMessage(EventId = 3002, Level = LogLevel.Debug, Message = "Temp folder '{Name}': delete of '{Path}' found no file.")]
        public static partial void DeleteNoFile(ILogger logger, Exception exception, string name, string path);

        [LoggerMessage(EventId = 3003, Level = LogLevel.Debug, Message = "Temp folder '{Name}' is read-only; cleanup pass ignored.")]
        public static partial void CleanupSkippedReadOnly(ILogger logger, string name);

        [LoggerMessage(EventId = 3004, Level = LogLevel.Debug, Message = "Temp folder '{Name}': volume scan before cleanup skipped — file activity or a pass is in progress.")]
        public static partial void VolumeScanSkippedBusy(ILogger logger, string name);

        [LoggerMessage(EventId = 3005, Level = LogLevel.Warning, Message = "Temp folder '{Name}': volume scan before cleanup failed.")]
        public static partial void VolumeScanBeforeCleanupFailed(ILogger logger, Exception exception, string name);

        [LoggerMessage(EventId = 3006, Level = LogLevel.Debug, Message = "Temp folder '{Name}': cleanup is disabled; pass ignored.")]
        public static partial void CleanupDisabled(ILogger logger, string name);

        [LoggerMessage(EventId = 3007, Level = LogLevel.Debug, Message = "Temp folder '{Name}': cleanup pass cancelled — file activity or a marker walk is in progress.")]
        public static partial void CleanupPassCancelled(ILogger logger, string name);

        [LoggerMessage(EventId = 3008, Level = LogLevel.Warning, Message = "Temp folder '{Name}': cleanup strategy failed; pass skipped.")]
        public static partial void CleanupStrategyFailed(ILogger logger, Exception exception, string name);

        [LoggerMessage(EventId = 3009, Level = LogLevel.Warning, Message = "Temp folder '{Name}': cleanup strategy returned an unsafe subfolder path; skipped: {Path}")]
        public static partial void CleanupPathOutsideRoot(ILogger logger, string name, string path);

        [LoggerMessage(EventId = 3010, Level = LogLevel.Information, Message = "Temp folder '{Name}': cleanup pass cancelled by concurrent file activity ({Deleted} deleted, {Skipped} skipped).")]
        public static partial void CleanupInterrupted(ILogger logger, string name, int deleted, int skipped);

        [LoggerMessage(EventId = 3011, Level = LogLevel.Information, Message = "Temp folder '{Name}': cleanup pass deleted {Deleted} of {Candidates} candidate folders under {Root} and skipped {Skipped} just-written ones.")]
        public static partial void CleanupDeletedSome(ILogger logger, string name, int deleted, int candidates, string root, int skipped);

        [LoggerMessage(EventId = 3012, Level = LogLevel.Information, Message = "Temp folder '{Name}': cleanup pass deleted {Deleted} of {Candidates} candidate folders under {Root}.")]
        public static partial void CleanupDeleted(ILogger logger, string name, int deleted, int candidates, string root);

        [LoggerMessage(EventId = 3013, Level = LogLevel.Debug, Message = "Temp folder '{Name}': cleanup pass deleted nothing ({Candidates} candidates under {Root}).")]
        public static partial void CleanupNothing(ILogger logger, string name, int candidates, string root);

        [LoggerMessage(EventId = 3014, Level = LogLevel.Debug, Message = "Temp folder '{Name}' read-only root '{Root}' verified readable.")]
        public static partial void ReadOnlyRootVerified(ILogger logger, string name, string root);

        [LoggerMessage(EventId = 3015, Level = LogLevel.Debug, Message = "Temp folder '{Name}': probe cleanup failed.")]
        public static partial void ProbeCleanupFailed(ILogger logger, Exception exception, string name);

        [LoggerMessage(EventId = 3016, Level = LogLevel.Debug, Message = "Temp folder '{Name}' root '{Root}' verified readable and writable.")]
        public static partial void RootVerified(ILogger logger, string name, string root);

        [LoggerMessage(EventId = 3017, Level = LogLevel.Debug, Message = "Temp folder '{Name}': staged file '{Path}' could not be removed.")]
        public static partial void StagedFileNotRemoved(ILogger logger, Exception exception, string name, string path);

        [LoggerMessage(EventId = 3018, Level = LogLevel.Warning, Message = "Temp folder '{Name}': failed to delete '{Path}' after retries.")]
        public static partial void DeleteFailed(ILogger logger, Exception exception, string name, string path);
    }
}
