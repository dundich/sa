namespace Sa.HybridFileStorage.Providers;

/// <summary>Stream helpers for storage implementations.</summary>
public static class ProviderStreams
{
    /// <summary>Open a private read/write staging file deleted when the caller disposes it.</summary>
    public static FileStream OpenTemporary()
    {
        var options = new FileStreamOptions
        {
            Mode = FileMode.CreateNew,
            Access = FileAccess.ReadWrite,
            Share = FileShare.None,
            Options = FileOptions.Asynchronous | FileOptions.DeleteOnClose | FileOptions.SequentialScan
        };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        return new FileStream(Path.Combine(Path.GetTempPath(), Path.GetRandomFileName()), options);
    }

    /// <summary>Read at most length bytes from the current position. Disposing this view leaves the source open.</summary>
    public static Stream LimitRead(Stream source, long length, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentOutOfRangeException.ThrowIfNegative(length);
        return new AccessReadStream(source, length, static _ => { }, cancellationToken);
    }
}
