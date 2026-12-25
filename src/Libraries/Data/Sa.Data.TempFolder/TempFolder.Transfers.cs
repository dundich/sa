namespace Sa.Data.TempFolder;

internal sealed partial class TempFolder
{
    public async ValueTask<string> TransferWithinAsync(string source, string destination, bool move, CancellationToken ct)
    {
        ThrowIfDisposed();
        ThrowIfReadOnly(nameof(TransferWithinAsync));
        using var lease = await _cleanupGate.EnterActivityAsync(ct).ConfigureAwait(false);
        var from = PathGuard.Resolve(RootPath, source);
        var to = PathGuard.Resolve(RootPath, destination);
        PathGuard.AssertNoSymlinkComponents(RootPath, from);
        PathGuard.AssertNoSymlinkComponents(RootPath, to);
        if (from.Equals(to, StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException("Paths coincide.");
        var parent = Path.GetDirectoryName(to) ?? throw new IOException("Missing destination directory.");
        Directory.CreateDirectory(parent);
        ct.ThrowIfCancellationRequested();
        if (move)
        {
            lock (Publication) File.Move(from, to, _options.OverwriteFiles);
            _volumeScanner.Invalidate(from);
        }
        else
        {
            string staging = Path.Combine(parent, $".sa-{Guid.CreateVersion7():N}.tmp");
            try
            {
                File.Copy(from, staging, false);
                ct.ThrowIfCancellationRequested();
                lock (Publication) File.Move(staging, to, _options.OverwriteFiles);
            }
            catch
            {
                DeletePartialWrite(staging);
                throw;
            }
        }
        RequestActivity(to);
        _volumeScanner.Invalidate(to);
        return to;
    }
}

/// <summary>Expected source size and UTC modification time, move and creation policies, and a final publication check.</summary>
public readonly record struct FileTransferGuard(long Size, DateTimeOffset Modified, bool Move, bool CreateOnly, Action Check);

internal sealed partial class TempFolder
{
    // Serialize only validation + rename with other publications in this process, never the data copy.
    private static readonly Lock Publication = new();

    public Task TransferGuardedAsync(string source, ITempFolderTransfers destinationFolder, string destination,
        FileTransferGuard guard, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(destinationFolder);
        ArgumentNullException.ThrowIfNull(guard.Check);
        ArgumentOutOfRangeException.ThrowIfNegative(guard.Size);
        if (destinationFolder is not TempFolder target) throw new NotSupportedException("Incompatible target folder.");
        return TransferGuardedCoreAsync(source, target, destination, guard, ct);
    }

    private async Task TransferGuardedCoreAsync(string source, TempFolder target, string destination,
        FileTransferGuard guard, CancellationToken ct)
    {
        ThrowIfDisposed();
        target.ThrowIfDisposed();
        if (guard.Move) ThrowIfReadOnly(nameof(TransferGuardedAsync));
        target.ThrowIfReadOnly(nameof(TransferGuardedAsync));
        using var lease = await _cleanupGate.EnterActivityAsync(ct).ConfigureAwait(false);
        using var other = ReferenceEquals(this, target) ? null : await target._cleanupGate.EnterActivityAsync(ct).ConfigureAwait(false);
        string from = PathGuard.Resolve(RootPath, source);
        string to = PathGuard.Resolve(target.RootPath, destination);
        if (from.Equals(to, StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException("Paths coincide.");
        PathGuard.AssertNoSymlinkComponents(target.RootPath, to);
        VerifySource(from, guard);
        var parent = Path.GetDirectoryName(to) ?? throw new IOException("Missing destination directory.");
        Directory.CreateDirectory(parent);
        bool overwrite = !guard.CreateOnly && target._options.OverwriteFiles;
        if (guard.Move)
        {
            Publish(from, from);
            _volumeScanner.Invalidate(from);
        }
        else
        {
            string staging = Path.Combine(parent, $".sa-{Guid.CreateVersion7():N}.tmp");
            try
            {
                ct.ThrowIfCancellationRequested();
                guard.Check();
                File.Copy(from, staging, false);
                Publish(from, staging);
            }
            catch
            {
                DeletePartialWrite(staging);
                throw;
            }
        }
        target.RequestActivity(to);
        target._volumeScanner.Invalidate(to);

        void Publish(string original, string candidate)
        {
            lock (Publication)
            {
                VerifySource(original, guard);
                PathGuard.AssertNoSymlinkComponents(target.RootPath, to);
                if (candidate != original) PathGuard.AssertNoSymlinkComponents(target.RootPath, candidate);
                if (new FileInfo(candidate).Length != guard.Size) throw new IOException("File size changed.");
                ct.ThrowIfCancellationRequested();
                guard.Check();
                ct.ThrowIfCancellationRequested();
                AtomicRename.Publish(candidate, to, overwrite);
            }
        }
    }

    private void VerifySource(string from, FileTransferGuard guard)
    {
        PathGuard.AssertNoSymlinkComponents(RootPath, from);
        var file = new FileInfo(from);
        if (file.Length != guard.Size || file.LastWriteTimeUtc != guard.Modified.UtcDateTime)
            throw new IOException("Source changed during transfer.");
    }
}
