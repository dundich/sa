namespace Sa.Data.TempFolder;

internal sealed partial class TempFolder
{
    internal async ValueTask<string> TransferWithinAsync(string source, string destination, bool move, CancellationToken ct)
    {
        ThrowIfDisposed();
        ThrowIfReadOnly(nameof(TransferWithinAsync));
        using var lease = await _cleanupGate.EnterActivityAsync(ct).ConfigureAwait(false);
        var from = PathGuard.Resolve(RootPath, source);
        var to = PathGuard.Resolve(RootPath, destination);
        PathGuard.AssertNoSymlinkComponents(RootPath, from);
        PathGuard.AssertNoSymlinkComponents(RootPath, to);
        if (from.Equals(to, StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException("Paths coincide.");
        var parent = Path.GetDirectoryName(to)!;
        Directory.CreateDirectory(parent);
        ct.ThrowIfCancellationRequested();
        if (move)
        {
            File.Move(from, to, _options.OverwriteFiles);
            _volumeScanner.Invalidate(from);
        }
        else
        {
            string staging = Path.Combine(parent, $".sa-{Guid.CreateVersion7():N}.tmp");
            try
            {
                File.Copy(from, staging, false);
                ct.ThrowIfCancellationRequested();
                File.Move(staging, to, _options.OverwriteFiles);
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
