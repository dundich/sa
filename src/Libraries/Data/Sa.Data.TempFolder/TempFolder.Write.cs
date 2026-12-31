using System.Security;

namespace Sa.Data.TempFolder;

internal sealed partial class TempFolder
{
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
}
