namespace Sa.Data.TempFolder;

internal sealed partial class TempFolder
{
    // Serialize validation and rename with other publications, never callbacks or data copies.
    private static readonly Lock Publication = new();

    public bool CanTransferTo(ITempFolder destination) => destination is TempFolder;

    public ValueTask<(string RelativePath, string AbsolutePath)> TransferAsync(
        string source, ITempFolder destinationFolder, string destination,
        FileTransferOptions options, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(source);
        ArgumentNullException.ThrowIfNull(destinationFolder);
        ArgumentException.ThrowIfNullOrWhiteSpace(destination);
        ArgumentNullException.ThrowIfNull(options);
        if (!Enum.IsDefined(options.Mode) || !Enum.IsDefined(options.WriteMode) || options.ExpectedSource is { Size: < 0 })
            throw new ArgumentOutOfRangeException(nameof(options));
        if (destinationFolder is not TempFolder target) throw new NotSupportedException("Incompatible target folder.");
        ThrowIfDisposed();
        target.ThrowIfDisposed();
        if (options.Mode == FileTransferMode.Move) ThrowIfReadOnly(nameof(TransferAsync));
        target.ThrowIfReadOnly(nameof(TransferAsync));
        return TransferCoreAsync(source, target, destination, options, cancellationToken);
    }

    private async ValueTask<(string RelativePath, string AbsolutePath)> TransferCoreAsync(
        string source, TempFolder target, string destination, FileTransferOptions options, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var lease = await _cleanupGate.EnterActivityAsync(cancellationToken).ConfigureAwait(false);
        using var other = ReferenceEquals(this, target) ? null : await target._cleanupGate.EnterActivityAsync(cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        ThrowIfDisposed();
        target.ThrowIfDisposed();
        string from = PathGuard.Resolve(RootPath, source);
        string to = PathGuard.Resolve(target.RootPath, destination);
        if (from.Equals(to, PathGuard.PathComparison)) throw new InvalidOperationException("Paths coincide.");
        PathGuard.AssertNoSymlinkComponents(target.RootPath, to);
        VerifySource(from, options.ExpectedSource);
        var parent = Path.GetDirectoryName(to) ?? throw new IOException("Missing destination directory.");
        Directory.CreateDirectory(parent);
        if (options.Mode == FileTransferMode.Move)
        {
            PublishTransfer(from, target, to, null, options, cancellationToken);
            _volumeScanner.Invalidate(from);
        }
        else
        {
            CheckAccess(options, cancellationToken);
            if (options.CheckAccess is not null)
            {
                // User code may have changed either path since initial validation.
                VerifySource(from, options.ExpectedSource);
                PathGuard.AssertNoSymlinkComponents(target.RootPath, to);
            }
            using var staging = new StagedFile(target, parent);
            await using (var sourceStream = new FileStream(from, FileMode.Open, FileAccess.Read, FileShare.Read,
                CopyBufferSize, FileOptions.Asynchronous | FileOptions.SequentialScan))
            {
                await staging.CopyAsync(sourceStream, cancellationToken).ConfigureAwait(false);
            }
            PublishTransfer(from, target, to, staging, options, cancellationToken);
        }
        target.FilePublished(to);
        return (Path.GetRelativePath(target.RootPath, to), to);
    }

    private static void CheckAccess(FileTransferOptions options, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        options.CheckAccess?.Invoke();
        cancellationToken.ThrowIfCancellationRequested();
    }

    private void PublishTransfer(string from, TempFolder target, string to, StagedFile? staging,
        FileTransferOptions options, CancellationToken cancellationToken)
    {
        CheckAccess(options, cancellationToken);
        lock (Publication)
        {
            ThrowIfDisposed();
            target.ThrowIfDisposed();
            VerifySource(from, options.ExpectedSource);
            PathGuard.AssertNoSymlinkComponents(target.RootPath, to);
            if (staging is not null)
            {
                PathGuard.AssertNoSymlinkComponents(target.RootPath, staging.FilePath);
                if (options.ExpectedSource is { } expected && new FileInfo(staging.FilePath).Length != expected.Size)
                    throw new IOException("File size changed.");
            }
            cancellationToken.ThrowIfCancellationRequested();
            bool overwrite = options.WriteMode == FileTransferWriteMode.Default && target._options.OverwriteFiles;
            if (staging is not null) staging.Publish(to, overwrite, native: true);
            else AtomicRename.Publish(from, to, overwrite);
            // POSIX rename can succeed without removing the source when both names
            // identify the same file. Never unlink a surviving (possibly replaced) path.
            if (options.Mode == FileTransferMode.Move && overwrite && File.Exists(from))
                throw new IOException("Cannot confirm move because the source path still exists.");
        }
    }

    private void VerifySource(string from, FileStamp? expected)
    {
        PathGuard.AssertNoSymlinkComponents(RootPath, from);
        var file = new FileInfo(from);
        // Reading Length also rejects missing sources and directories before a native rename.
        var size = file.Length;
        if (expected is { } stamp && (size != stamp.Size || file.LastWriteTimeUtc != stamp.LastModifiedAt.UtcDateTime))
            throw new IOException("Source changed during transfer.");
    }
}
