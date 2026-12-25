namespace Sa.Data.TempFolder;

/// <summary>Optional atomic creation and native transfers between compatible folders.</summary>
public interface ITempFolderTransfers : ITempFolder
{
    /// <summary>Publish only if the relative path is free. The caller owns the source stream.</summary>
    ValueTask<(string RelativePath, string AbsolutePath)> CreateNewAsync(Stream source, string path, CancellationToken ct);
    /// <summary>Copy or move within this root and return the absolute destination path.</summary>
    ValueTask<string> TransferWithinAsync(string source, string destination, bool move, CancellationToken ct);
    /// <summary>Verify the source and invoke the guard before publication. Reject incompatible folders before writing.</summary>
    Task TransferGuardedAsync(string source, ITempFolderTransfers destinationFolder, string destination,
        FileTransferGuard guard, CancellationToken ct);
}
