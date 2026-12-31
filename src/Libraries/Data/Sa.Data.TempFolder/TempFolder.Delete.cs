using Sa.Classes;

namespace Sa.Data.TempFolder;

internal sealed partial class TempFolder
{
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
}
