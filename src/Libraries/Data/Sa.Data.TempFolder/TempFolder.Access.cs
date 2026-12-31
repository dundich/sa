namespace Sa.Data.TempFolder;

internal sealed partial class TempFolder
{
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
}
