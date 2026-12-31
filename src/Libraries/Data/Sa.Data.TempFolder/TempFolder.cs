using Microsoft.Extensions.Logging;
using Sa.Classes;
using Sa.Data.TempFolder.Cleanup;
using Sa.Data.TempFolder.Naming;
using System.Runtime.CompilerServices;
using System.Security;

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

    /// <inheritdoc />
    public string CreateSubfolder(string? subfolder = null)
    {
        ThrowIfDisposed();
        ThrowIfReadOnly(nameof(CreateSubfolder));

        string full;
        if (string.IsNullOrWhiteSpace(subfolder))
        {
            // The strategy's output goes through the guard too: a hostile or buggy strategy
            // cannot hand out a name that escapes the root.
            full = PathGuard.Resolve(RootPath, _namingStrategy.CreateFolderName(_options));
        }
        else
        {
            full = PathGuard.Resolve(RootPath, subfolder);
        }

        // A link planted inside the root must not redirect the new folder: creation and every
        // later write through the returned path would otherwise land in the link's target.
        PathGuard.AssertNoSymlinkComponents(RootPath, full);

        // Shared activity side: a concurrent cleanup pass can neither start while this creation
        // runs nor survive one already under way, so the returned folder cannot be taken back
        // mid-call. The wait only bites when a pass is active (and cancels it); otherwise the
        // lease is already complete and this does not block.
        // CreateSubfolder is synchronous by contract and the lease is a lock acquisition: the
        // continuations inside the gate run on the thread pool, so blocking here cannot deadlock.
#pragma warning disable S4462 // synchronous CreateSubfolder contract
        using var lease = _cleanupGate
            .EnterActivityAsync(CancellationToken.None)
            .AsTask()
            .GetAwaiter()
            .GetResult();
#pragma warning restore S4462

        Directory.CreateDirectory(full);
        return full;
    }

    /// <inheritdoc />
    public ValueTask<(string RelativePath, string AbsolutePath)> WriteAsync(
        Stream source, string path, CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        ThrowIfReadOnly(nameof(WriteAsync));
        ArgumentNullException.ThrowIfNull(source);

        if (string.IsNullOrWhiteSpace(path))
        {
            throw new ArgumentException("A file path relative to the root is required.", nameof(path));
        }

        return WriteInActivityAsync(source, path, false, cancellationToken);
    }

    public ValueTask<(string RelativePath, string AbsolutePath)> CreateNewAsync(
        Stream source, string path, CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        ThrowIfReadOnly(nameof(CreateNewAsync));
        ArgumentNullException.ThrowIfNull(source);
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        return WriteInActivityAsync(source, path, true, cancellationToken);
    }

    private async ValueTask<(string RelativePath, string AbsolutePath)> WriteInActivityAsync(
        Stream source, string path, bool createOnly, CancellationToken cancellationToken)
    {
        // The whole write is one activity: no cleanup pass can run between the parent creation
        // and the last byte (a running one is cancelled by this very entry).
        using var lease = await _cleanupGate.EnterActivityAsync(cancellationToken).ConfigureAwait(false);

        return await WriteCoreAsync(source, path, createOnly, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public ValueTask<(string RelativePath, string AbsolutePath)> CopyFileAsync(
        string sourcePath, string? subfolder = null, CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        ThrowIfReadOnly(nameof(CopyFileAsync));
        ArgumentNullException.ThrowIfNull(sourcePath);
        cancellationToken.ThrowIfCancellationRequested();

        if (!File.Exists(sourcePath))
        {
            throw new FileNotFoundException($"Source file not found: '{sourcePath}'.", sourcePath);
        }

        var fileName = Path.GetFileName(sourcePath);
        if (fileName is "" or "." or "..")
        {
            throw new ArgumentException($"'{sourcePath}' does not name a file.", nameof(sourcePath));
        }

        // The source file may live anywhere on disk, but its *name* is about to become a name
        // inside the temp folder — reject injection-style characters before creating anything.
        if (PathGuard.HasUnsafeCharacters(fileName))
        {
            throw new SecurityException(
                $"Source file name '{fileName}' contains characters not allowed inside the temp folder.");
        }

        return CopyInActivityAsync(sourcePath, fileName, subfolder, cancellationToken);
    }

    private async ValueTask<(string RelativePath, string AbsolutePath)> CopyInActivityAsync(
        string sourcePath, string fileName, string? subfolder, CancellationToken cancellationToken)
    {
        // Source file name validated; from here on everything — directory creation, the
        // overwrite policy check, opening the source and the copy itself — is one activity
        // against the cleanup pass (see WriteAsync).
        using var lease = await _cleanupGate.EnterActivityAsync(cancellationToken).ConfigureAwait(false);

        // No subfolder given → build one from the naming strategy, per spec.
        var directory = string.IsNullOrWhiteSpace(subfolder)
            ? CreateSubfolder()
            : PathGuard.Resolve(RootPath, subfolder);

        // Same guard as CreateSubfolder/WriteAsync: the directory (and the file name below) must
        // not traverse a link — CreateDirectory would create the tree inside the link's target.
        PathGuard.AssertNoSymlinkComponents(RootPath, directory);
        Directory.CreateDirectory(directory);

        var destination = Path.Combine(directory, fileName);
        if (!PathGuard.IsInside(RootPath, destination))
        {
            throw new SecurityException(
                $"Copying '{sourcePath}' would land outside the temp root '{RootPath}': '{destination}'.");
        }

        if (!_options.OverwriteFiles && File.Exists(destination))
        {
            // Same policy as WriteAsync, checked before the source is even opened.
            throw new IOException(
                $"File '{destination}' already exists and OverwriteFiles is false.");
        }

        var relative = Path.GetRelativePath(RootPath, destination);

        await using var source = new FileStream(
            sourcePath, FileMode.Open, FileAccess.Read, FileShare.Read,
            CopyBufferSize, FileOptions.Asynchronous | FileOptions.SequentialScan);

        return await WriteCoreAsync(source, relative, false, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public Task<bool> ReadAsync(
        string path,
        Func<Stream, CancellationToken, Task> loadStream,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(loadStream);

        if (string.IsNullOrWhiteSpace(path))
        {
            throw new ArgumentException("A file path relative to the root is required.", nameof(path));
        }

        cancellationToken.ThrowIfCancellationRequested();

        // Validated before the gate: a hostile or wrong path must not cancel a running pass.
        var full = PathGuard.Resolve(RootPath, path);

        if (Directory.Exists(full))
        {
            throw new InvalidOperationException(
                $"Path '{path}' points at a directory ('{full}'); a file path is required.");
        }

        // Resolving is textual, so a link planted inside the root could still point this read at
        // a file outside it: reading through a link is a containment escape like any other.
        PathGuard.AssertNoSymlinkComponents(RootPath, full);

        return ReadFileAsync(full, loadStream, cancellationToken);
    }

    private async Task<bool> ReadFileAsync(
        string full, Func<Stream, CancellationToken, Task> loadStream, CancellationToken cancellationToken)
    {
        // The whole read is one activity: no cleanup pass can run between the existence check
        // and the end of the callback (a running one is cancelled by this very entry), so the
        // file is never deleted under the open stream.
        using var lease = await _cleanupGate.EnterActivityAsync(cancellationToken).ConfigureAwait(false);

        if (!File.Exists(full))
        {
            return false;
        }

        // Only the open may race a vanish. The callback runs outside any catch: a
        // FileNotFoundException raised by the caller's own code reaches it unchanged — "no file"
        // here means *this file* is gone, not that the callback could not find something it wanted.
        FileStream stream;
        try
        {
            stream = new FileStream(
                full, FileMode.Open, FileAccess.Read, FileShare.Read,
                CopyBufferSize, FileOptions.Asynchronous | FileOptions.SequentialScan);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            // Deleted out-of-band between the check and the open — a vanished file reads as
            // "not found" instead of failing the caller.
            Log.ReadNoFile(_logger, ex, Name, full);
            return false;
        }

        await using (stream)
        {
            await loadStream(stream, cancellationToken).ConfigureAwait(false);
        }

        // A read counts as activity too: without this a folder that is only ever read from
        // would age out exactly like an unused one.
        RequestActivity(full);

        return true;
    }

    /// <inheritdoc />
    public Task<bool> DeleteFileAsync(string path, CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        ThrowIfReadOnly(nameof(DeleteFileAsync));

        if (string.IsNullOrWhiteSpace(path))
        {
            throw new ArgumentException("A file path relative to the root is required.", nameof(path));
        }

        cancellationToken.ThrowIfCancellationRequested();

        // Validated before the gate: a hostile or wrong path must not cancel a running pass.
        var full = PathGuard.Resolve(RootPath, path);

        if (Directory.Exists(full))
        {
            throw new InvalidOperationException(
                $"Path '{path}' points at a directory ('{full}'); a file path is required.");
        }

        // A delete is destructive: without this check a directory link planted inside the root
        // (`root/up_cache -> /var/www`) would make File.Delete unlink the target's file, outside
        // the root — the same vector WriteAsync and CopyFileAsync already refuse.
        PathGuard.AssertNoSymlinkComponents(RootPath, full);

        return DeleteFileInActivityAsync(full, cancellationToken);
    }

    private async Task<bool> DeleteFileInActivityAsync(string full, CancellationToken cancellationToken)
    {
        // The whole delete is one activity: no cleanup pass can run between the existence check
        // and the last attempt (a running one is cancelled by this very entry), so the pass can
        // neither take the folder's contents mid-delete nor be taken by surprise.
        using var lease = await _cleanupGate.EnterActivityAsync(cancellationToken).ConfigureAwait(false);

        try
        {
            var deleted = await Retry.Linear(
                static (string target, CancellationToken token) =>
                {
                    lock (Publication)
                    {
                        token.ThrowIfCancellationRequested();
                        if (!File.Exists(target)) return ValueTask.FromResult(false);
                        File.Delete(target);
                        return ValueTask.FromResult(true);
                    }
                },
                full,
                retryCount: 3,
                initialDelay: 100,
                shouldRetry: static (ex, _) => ex is IOException or UnauthorizedAccessException,
                cancellationToken: cancellationToken).ConfigureAwait(false);

            // The delete does not move the top-level folder's stamp — drop the cached size so the
            // next scan re-measures instead of serving the pre-delete total (deep deletes would
            // otherwise never reach the recovery edge of the volume event).
            if (deleted) _volumeScanner.Invalidate(full);
            return deleted;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            // The file (or its directory) vanished out-of-band between the check and the delete
            // — a vanished file reads as "not deleted" instead of failing the caller.
            Log.DeleteNoFile(_logger, ex, Name, full);
            return false;
        }
    }

    /// <inheritdoc />
    public IAsyncEnumerable<string> EnumerateFilesAsync(
        string pattern,
        string? subfolder = null,
        bool recursive = false,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();

        if (string.IsNullOrWhiteSpace(pattern) || Path.IsPathRooted(pattern) ||
            pattern.AsSpan().ContainsAny('/', '\\') || pattern is "." or "..")
        {
            throw new ArgumentException("A file name pattern without directory components is required.", nameof(pattern));
        }

        var directory = string.IsNullOrWhiteSpace(subfolder)
            ? RootPath
            : PathGuard.Resolve(RootPath, subfolder);

        // The *search root* itself must not be a link either: attributes skipped below filter the
        // entries a walk yields, never the directory it starts in. Following a linked subfolder
        // would report files that live outside the root under textually-inside paths — the same
        // containment escape CreateSubfolder/WriteAsync/ReadAsync/DeleteFileAsync already refuse.
        // Checked before the existence probe: a dangling link reads as "not there", and silently
        // yielding nothing would hide the escape instead of rejecting it.
        PathGuard.AssertNoSymlinkComponents(RootPath, directory);

        return EnumerateFilesCoreAsync(directory, pattern, recursive, cancellationToken);
    }

    private async IAsyncEnumerable<string> EnumerateFilesCoreAsync(
        string directory,
        string pattern,
        bool recursive,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var lease = await _cleanupGate.EnterActivityAsync(cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        ThrowIfDisposed();
        PathGuard.AssertNoSymlinkComponents(RootPath, directory);
        if (!Directory.Exists(directory))
        {
            yield break;
        }

        var enumerationOptions = new EnumerationOptions
        {
            RecurseSubdirectories = recursive,
            IgnoreInaccessible = true,
            // Reparse points are skipped exactly like the volume scan and the cleanup walk do it:
            // following a linked directory would walk — and report paths from — a tree that lives
            // outside the root, and a link cycle would never finish.
            AttributesToSkip = FileAttributes.ReparsePoint,
        };

        foreach (var file in Directory.EnumerateFiles(directory, pattern, enumerationOptions))
        {
            cancellationToken.ThrowIfCancellationRequested();
            yield return file;
            await Task.Yield();
        }

        cancellationToken.ThrowIfCancellationRequested();
    }

    /// <inheritdoc />
    public async ValueTask<int> CleanupExpiredAsync(CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        cancellationToken.ThrowIfCancellationRequested();

        if (_options.ReadOnly)
        {
            Log.CleanupSkippedReadOnly(_logger, Name);
            return 0;
        }

        await ScanVolumeBeforeCleanupAsync(cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();

        ThrowIfDisposed();

        // Deliberately *after* the scan: the measurement only reports and deletes nothing, so a
        // disabled cleanup must not switch volume tracking off (with the default
        // VolumeScanInterval = 0 the pre-cleanup scan is its only trigger).
        if (!_options.CleanupEnabled)
        {
            Log.CleanupDisabled(_logger, Name);
            return 0;
        }

        // Deletion yields to activity: the pass does not start while a read or write is in
        // flight (TryEnterCleanup → null → this pass is cancelled, the next interval retries),
        // and an arriving operation cancels pass.Token — the deletion then ends by cancellation
        // at its next checkpoint instead of racing the operation.
        using var pass = _cleanupGate.TryEnterCleanup(cancellationToken);

        if (pass is null)
        {
            Log.CleanupPassCancelled(_logger, Name);
            return 0;
        }

        return await DeleteCandidatesAsync(pass, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Runs the pre-cleanup volume measurement when tracking is on. Reporting only: a busy
    /// instance skips the walk, and a failed measurement never loses the cleanup pass.
    /// </summary>
    private async ValueTask ScanVolumeBeforeCleanupAsync(CancellationToken cancellationToken)
    {
        if (!ShouldTrackVolume())
        {
            return;
        }

        // Cheap pre-check: when activity is in flight the pass below cannot start anyway, so
        // a full tree walk would be pure waste. A measurement is reporting only, so it does
        // not depend on the pass.
        if (_cleanupGate.IsBusy)
        {
            Log.VolumeScanSkippedBusy(_logger, Name);
            return;
        }

        try
        {
            await _volumeScanner.ScanAsync(_options, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (ex is not ObjectDisposedException)
        {
            // Age-based cleanup does not depend on the measurement — never lose the pass to it.
            Log.VolumeScanBeforeCleanupFailed(_logger, ex, Name);
        }
    }

    /// <summary>
    /// Deletes one pass's candidates under <paramref name="pass"/>, honouring the per-pass budget
    /// and reporting the outcome. An arriving activity ends the pass by cancellation and returns
    /// the partial count.
    /// </summary>
    private async ValueTask<int> DeleteCandidatesAsync(
        CleanupGate.CleanupLease pass, CancellationToken cancellationToken)
    {
        var deleted = 0;
        var skipped = 0;

        try
        {
            var selected = TrySelectCandidates(out var candidates);
            cancellationToken.ThrowIfCancellationRequested();
            if (!selected)
            {
                return 0;
            }

            // The instance — not the strategy — owns the per-pass budget: a custom strategy that
            // returns more candidates is truncated here, so one pass can never run unbounded.
            var budget = Math.Max(_options.MaxFoldersPerPass, 0);

            foreach (var path in candidates.Take(budget))
            {
                var outcome = await DeleteCandidateAsync(path, pass.Token).ConfigureAwait(false);

                if (outcome == CandidateOutcome.Deleted)
                {
                    deleted++;
                }
                else if (outcome == CandidateOutcome.Skipped)
                {
                    skipped++;
                }
            }

            cancellationToken.ThrowIfCancellationRequested();
            LogCleanupResult(deleted, skipped, candidates.Count);
            return deleted;
        }
        catch (OperationCanceledException)
        {
            cancellationToken.ThrowIfCancellationRequested();
            // Activity or disposal interrupted this pass. Report completed deletions.
            Log.CleanupInterrupted(_logger, Name, deleted, skipped);
            return deleted;
        }
    }

    /// <summary>
    /// Asks the strategy for this pass's candidates. A failing strategy is logged and reported as
    /// <see langword="false"/> (the pass is skipped); cancellation is the caller's and propagates.
    /// </summary>
    private bool TrySelectCandidates(out IReadOnlyList<string> candidates)
    {
        try
        {
            candidates = _cleanupStrategy.SelectForDeletion(new CleanupContext
            {
                RootPath = RootPath,
                Options = _options,
                TimeProvider = _timeProvider,
            });

            return true;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            Log.CleanupStrategyFailed(_logger, ex, Name);
            candidates = [];
            return false;
        }
    }

    /// <summary>
    /// Applies the per-candidate guards — root containment, a not-yet-landed activity marker — and
    /// deletes the folder, reporting what the pass should count.
    /// </summary>
    private async ValueTask<CandidateOutcome> DeleteCandidateAsync(
        string path, CancellationToken passToken)
    {
        // Caller cancellation and an arriving write both land here: the pass stops
        // before its next deletion rather than racing the operation.
        passToken.ThrowIfCancellationRequested();

        if (!Path.IsPathFullyQualified(path) || !PathGuard.IsInside(RootPath, path) ||
            Path.GetRelativePath(RootPath, path) == ".")
        {
            Log.CleanupPathOutsideRoot(_logger, Name, path);
            return CandidateOutcome.Ignored;
        }

        path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        if (_debouncer.HasPendingWithin(path))
        {
            // The subtree was just written to and its debounced activity markers have
            // not landed yet — deleting now would take the fresh file with it. The next
            // pass sees the refreshed markers (or retries once they land).
            return CandidateOutcome.Skipped;
        }

        if (!await TryDeleteAsync(path, passToken).ConfigureAwait(false))
        {
            return CandidateOutcome.Ignored;
        }

        // A nested candidate's deletion leaves the top-level folder's stamp (the cache
        // key) untouched — invalidate so the next scan reports the real total.
        _volumeScanner.Invalidate(path);
        return CandidateOutcome.Deleted;
    }

    private void LogCleanupResult(int deleted, int skipped, int candidates)
    {
        if (skipped > 0)
        {
            Log.CleanupDeletedSome(_logger, Name, deleted, candidates, RootPath, skipped);
        }
        else if (deleted > 0)
        {
            Log.CleanupDeleted(_logger, Name, deleted, candidates, RootPath);
        }
        else
        {
            Log.CleanupNothing(_logger, Name, candidates, RootPath);
        }
    }

    /// <inheritdoc />
    public ValueTask EnsureAccessAsync(CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        cancellationToken.ThrowIfCancellationRequested();

        EnsureRootExists();
        VerifyRootIsListable();

        if (_options.ReadOnly)
        {
            // Read-only: no write / create / delete probes — the instance must not mutate anything.
            Log.ReadOnlyRootVerified(_logger, Name, RootPath);
            return ValueTask.CompletedTask;
        }

        ProbeWritableRoot();

        Log.RootVerified(_logger, Name, RootPath);
        return ValueTask.CompletedTask;
    }

    /// <summary>
    /// Creates the root when it is missing — read-write instances only: a read-only instance
    /// refuses instead of mutating the filesystem.
    /// </summary>
    private void EnsureRootExists()
    {
        if (Directory.Exists(RootPath))
        {
            return;
        }

        if (_options.ReadOnly)
        {
            throw new InvalidOperationException(
                $"Temp folder '{Name}' root '{RootPath}' does not exist and cannot be created: the instance is read-only.");
        }

        try
        {
            Directory.CreateDirectory(RootPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new InvalidOperationException(
                $"Temp folder '{Name}': cannot create root '{RootPath}'.", ex);
        }
    }

    /// <summary>Read check (both modes): the root must be listable.</summary>
    private void VerifyRootIsListable()
    {
        try
        {
            foreach (var _ in Directory.EnumerateFileSystemEntries(RootPath))
            {
                break;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new InvalidOperationException(
                $"Temp folder '{Name}': root '{RootPath}' cannot be listed (read access failed).", ex);
        }
    }

    /// <summary>
    /// Write / create / delete probe: a throwaway file and folder, removed again on the way out.
    /// </summary>
    private void ProbeWritableRoot()
    {
        var probeFolder = Path.Combine(RootPath, $".sa_probe_{Guid.CreateVersion7():N}");
        var probeFile = Path.Combine(probeFolder, "probe.tmp");

        try
        {
            Directory.CreateDirectory(probeFolder);

            using (var stream = new FileStream(probeFile, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.WriteByte(0);
                stream.Flush(flushToDisk: true);
            }

            File.Delete(probeFile);
            Directory.Delete(probeFolder);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            RemoveProbeBestEffort(probeFile, probeFolder);

            throw new InvalidOperationException(
                $"Temp folder '{Name}': root '{RootPath}' failed the write/create/delete access probe.", ex);
        }
    }

    /// <summary>Best effort: a failed probe must not leave debris behind.</summary>
    private void RemoveProbeBestEffort(string probeFile, string probeFolder)
    {
        try
        {
            if (File.Exists(probeFile)) File.Delete(probeFile);
            if (Directory.Exists(probeFolder)) Directory.Delete(probeFolder);
        }
        catch (Exception cleanupEx) when (cleanupEx is IOException or UnauthorizedAccessException)
        {
            Log.ProbeCleanupFailed(_logger, cleanupEx, Name);
        }
    }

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

    private async ValueTask<(string RelativePath, string AbsolutePath)> WriteCoreAsync(
        Stream source, string path, bool createOnly, CancellationToken cancellationToken)
    {
        var full = PathGuard.Resolve(RootPath, path);

        // Before anything is created or opened: no component — the file name included — may be a
        // link. Overwriting through a file symlink would truncate its target, and a linked
        // directory would take the new file outside the root.
        PathGuard.AssertNoSymlinkComponents(RootPath, full);

        if (Directory.Exists(full))
        {
            throw new InvalidOperationException(
                $"Path '{path}' points at a directory ('{full}'); a file path is required.");
        }

        if (!createOnly && !_options.OverwriteFiles && File.Exists(full))
        {
            throw new IOException(
                $"File '{full}' already exists and OverwriteFiles is false.");
        }

        var parent = Path.GetDirectoryName(full);
        if (!string.IsNullOrEmpty(parent))
        {
            Directory.CreateDirectory(parent);
        }

        // Smart preallocation: an already-sized source reserves its length up front so the file
        // never grows in chunks while the copy runs; a stream of unknown length writes through
        // the normal buffered path (the copy is going to fill it anyway).
        var targetOptions = new FileStreamOptions
        {
            // The staging name is unique, so it is always created fresh; the overwrite policy is
            // enforced by the rename below (and by the pre-check above, for a friendly message).
            Mode = FileMode.CreateNew,
            Access = FileAccess.Write,
            Share = FileShare.None,
            BufferSize = CopyBufferSize,
            Options = FileOptions.Asynchronous | FileOptions.SequentialScan,
        };

        if (source.CanSeek)
        {
            // The copy writes from the current position to the end — reserve exactly what will
            // land, or a partially-advanced source would leave zero padding at the tail.
            var remaining = source.Length - source.Position;
            if (remaining > 0 && remaining <= int.MaxValue)
            {
                targetOptions.PreallocationSize = (int)remaining;
            }
        }

        // The copy lands in a sibling temp file first and is renamed into place only once complete:
        // a reader never sees a truncated target, and a failed or cancelled copy leaves an
        // existing file exactly as it was (a plain FileMode.Create would already have destroyed it).
        var staging = Path.Combine(
            parent ?? RootPath, $".sa-{Guid.CreateVersion7():N}.tmp");

        try
        {
            await using (var target = new FileStream(staging, targetOptions))
            {
                await source.CopyToAsync(target, cancellationToken).ConfigureAwait(false);
            }

            // Same directory → same volume → an atomic rename. OverwriteFiles=false keeps the
            // no-clobber promise even when the target appeared while the copy was running.
            lock (Publication)
            {
                cancellationToken.ThrowIfCancellationRequested();
                PathGuard.AssertNoSymlinkComponents(RootPath, full);
                if (createOnly) AtomicRename.Publish(staging, full, false);
                else File.Move(staging, full, overwrite: _options.OverwriteFiles);
            }
        }
        catch
        {
            // A failed or cancelled copy must not leave a half-written file behind: a reader
            // would take it for complete, and a later CreateNew write would trip over the name.
            DeletePartialWrite(staging);
            throw;
        }

        // Debounced activation of the file's own directory and every ancestor up to the root:
        // nested cleanup ages those levels too, and overwrites alone never move a directory's
        // mtime. A file lying directly in the root has no aging parent — no request.
        RequestActivity(full);

        // The volume cache is keyed by directory stamps, and an overwrite moves none of them —
        // drop the affected top-level entry so the next scan re-measures instead of serving the
        // pre-write total.
        _volumeScanner.Invalidate(full);

        return (Path.GetRelativePath(RootPath, full), full);
    }

    /// <summary>
    /// Best-effort removal of a staged partial write after a failed or cancelled copy. The file is
    /// never the target itself — the original, if any, is untouched — this only stops the staging
    /// name from lingering.
    /// </summary>
    private void DeletePartialWrite(string stagingPath)
    {
        try
        {
            // A native transfer may have copied a Windows read-only attribute before a veto.
            if (OperatingSystem.IsWindows() && File.Exists(stagingPath))
            {
                var attributes = File.GetAttributes(stagingPath);
                if ((attributes & (FileAttributes.ReadOnly | FileAttributes.ReparsePoint)) == FileAttributes.ReadOnly)
                    File.SetAttributes(stagingPath, attributes & ~FileAttributes.ReadOnly);
            }
            File.Delete(stagingPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or DirectoryNotFoundException)
        {
            Log.StagedFileNotRemoved(_logger, ex, Name, stagingPath);
        }
    }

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

    private async ValueTask<bool> TryDeleteAsync(string path, CancellationToken cancellationToken)
    {
        var found = false;

        try
        {
            await Retry.Linear(
                (string target, CancellationToken token) =>
                {
                    // Re-check per attempt: a concurrent cleaner may have removed it already,
                    // which is success, not a retryable failure.
                    if (Directory.Exists(target))
                    {
                        // It was there, so the removal is ours to report. Marked before the call:
                        // an attempt that throws mid-delete and a retry that then finds it gone
                        // must still count (the folder has effectively been removed).
                        PathGuard.AssertNoSymlinkComponents(RootPath, target);
                        token.ThrowIfCancellationRequested();
                        found = true;
                        Directory.Delete(target, recursive: true);
                    }

                    return ValueTask.FromResult(true);
                },
                path,
                retryCount: 3,
                initialDelay: 100,
                shouldRetry: static (ex, _) => ex is IOException or UnauthorizedAccessException,
                cancellationToken: cancellationToken).ConfigureAwait(false);

            // A folder that vanished between selection and deletion (or was removed by an
            // out-of-band process) is not a deletion this pass performed — no phantom count.
            return found;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (SecurityException)
        {
            Log.CleanupPathOutsideRoot(_logger, Name, path);
            return false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.DeleteFailed(_logger, ex, Name, path);
            return false;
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

    /// <summary>How one cleanup pass treated a strategy candidate.</summary>
    private enum CandidateOutcome
    {
        /// <summary>Not counted as deleted, nor as a just-written skip (outside the root, or failed/vanished).</summary>
        Ignored,

        /// <summary>Deferred: the folder's debounced activity markers have not landed yet.</summary>
        Skipped,

        /// <summary>Deleted by this pass.</summary>
        Deleted,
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
