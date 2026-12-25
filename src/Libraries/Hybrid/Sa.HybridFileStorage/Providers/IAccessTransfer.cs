using Sa.HybridFileStorage.Domain;

namespace Sa.HybridFileStorage.Providers;

/// <summary>Native transfer within an authorized session. Verify the expected source and enforce destination write conditions.</summary>
public interface IAccessTransfer
{
    /// <summary>Whether this provider can transfer to the destination under access control.</summary>
    bool SupportsRoute(IFileStorage destination);

    /// <summary>Invoke guard.Check before committing. A move must be atomic unless the provider implements IConditionalSourceDelete. Only copies may return null before mutation for streaming fallback.</summary>
    Task<StorageResult?> TryTransferAsync(FileId source, IFileStorage destination, UploadFileInput input,
        FileMetadata expected, TransferGuard guard, CancellationToken ct);
}
