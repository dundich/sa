namespace Sa.Data.TempFolder;

internal sealed partial class TempFolder
{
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
}
