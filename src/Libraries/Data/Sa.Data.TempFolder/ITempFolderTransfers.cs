namespace Sa.Data.TempFolder;

/// <summary>Optional atomic creation and native transfers between compatible folders.</summary>
public interface ITempFolderTransfers : ITempFolder
{
    /// <summary>Checks implementation compatibility. File permissions and atomic rename support are checked on use.</summary>
    bool CanTransferTo(ITempFolder destination);

    /// <summary>Publish only if the path is free. The caller owns the source stream.</summary>
    /// <exception cref="DestinationExistsException">The destination already exists.</exception>
    ValueTask<(string RelativePath, string AbsolutePath)> CreateNewAsync(
        Stream source, string path, CancellationToken cancellationToken);

    /// <summary>
    /// Copy or move a file and return both paths in the destination folder.
    /// Pass this instance as the destination folder for a transfer within the same root.
    /// Moves require an atomic rename, so moving across volumes can fail.
    /// </summary>
    /// <exception cref="NotSupportedException">The destination implementation is incompatible.</exception>
    /// <exception cref="DestinationExistsException">The destination exists and overwriting is disabled.</exception>
    /// <exception cref="IOException">The source stamp differs, publication fails, or the source
    /// path still exists after an overwrite move (for example, two hard links to one file).</exception>
    ValueTask<(string RelativePath, string AbsolutePath)> TransferAsync(
        string source, ITempFolder destinationFolder, string destination,
        FileTransferOptions options, CancellationToken cancellationToken);
}
