using Sa.HybridFileStorage.Domain;

namespace Sa.HybridFileStorage.Providers;

/// <summary>Provider-side copy or move without stream interceptors or an access session.</summary>
public interface INativeTransfer
{
    /// <summary>True when a move verifies the source version and commits both changes atomically.</summary>
    bool AtomicMove => false;
    /// <summary>True when Hybrid must delete the original after a successful copy. Incompatible with AtomicMove.</summary>
    bool CopyOnly => false;
    /// <summary>Return null only for an unsupported route before any side effects. Throw on failure after starting the transfer.</summary>
    Task<StorageResult?> TryTransferAsync(FileId source, IFileStorage destination, UploadFileInput input,
        FileMetadata metadata, bool move, CancellationToken ct);
}
