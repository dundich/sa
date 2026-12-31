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
        var directory = Path.TrimEndingDirectorySeparator(full);
        if (_options.AgeSource == TempFolderAgeSource.LastWriteTime &&
            !string.Equals(directory, Path.TrimEndingDirectorySeparator(RootPath), PathGuard.PathComparison))
        {
            _debouncer.Request(directory);
        }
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

        using var staging = new StagedFile(this, parent ?? RootPath);
        await staging.WriteAsync(source, cancellationToken).ConfigureAwait(false);
        lock (Publication)
        {
            cancellationToken.ThrowIfCancellationRequested();
            PathGuard.AssertNoSymlinkComponents(RootPath, full);
            staging.Publish(full, !createOnly && _options.OverwriteFiles, native: createOnly);
        }

        FilePublished(full);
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
