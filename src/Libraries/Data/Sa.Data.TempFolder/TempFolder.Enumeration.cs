using System.Runtime.CompilerServices;

namespace Sa.Data.TempFolder;

internal sealed partial class TempFolder
{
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
            if (StagedFile.ShouldSkip(file)) continue;
            yield return file;
            await Task.Yield();
        }

        cancellationToken.ThrowIfCancellationRequested();
    }
}
