namespace Sa.Data.TempFolder;

/// <summary>Source metadata checked before transfer and again before publication.</summary>
/// <param name="Size">File length in bytes.</param>
/// <param name="LastModifiedAt">Last write time, compared in UTC.</param>
public readonly record struct FileStamp(long Size, DateTimeOffset LastModifiedAt);

/// <summary>How to handle the original file.</summary>
public enum FileTransferMode
{
    /// <summary>Keep the original file.</summary>
    Copy,
    /// <summary>Rename the original file atomically.</summary>
    Move
}

/// <summary>Destination conflict policy.</summary>
public enum FileTransferWriteMode
{
    /// <summary>Use the destination folder's overwrite policy.</summary>
    Default,
    /// <summary>Reject an existing destination even when the folder permits overwrites.</summary>
    CreateNew
}

/// <summary>Options for one native file transfer. The default operation copies the file.</summary>
public sealed record FileTransferOptions
{
    /// <summary>Copy or move the source.</summary>
    public FileTransferMode Mode { get; init; }

    /// <summary>How to handle an existing destination.</summary>
    public FileTransferWriteMode WriteMode { get; init; }

    /// <summary>Optional source metadata. A stamp does not detect changes preserving both values.</summary>
    public FileStamp? ExpectedSource { get; init; }

    /// <summary>
    /// Called outside the publication lock before copying and before final validation and rename.
    /// Throw to veto publication. The check must tolerate repeated calls.
    /// Access checks and the filesystem rename are separate operations. Source metadata
    /// is rechecked under the publication lock when an expected stamp is supplied.
    /// </summary>
    public Action? CheckAccess { get; init; }
}
