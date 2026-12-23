using Sa.HybridFileStorage.Domain;

namespace Sa.HybridFileStorage;

/// <summary>Outcome of a non-atomic copy followed by deletion.</summary>
/// <param name="Destination">The committed copy.</param>
/// <param name="SourceDeleted">Whether the source provider acknowledged deletion.</param>
public sealed record FileMoveResult(StorageResult Destination, bool SourceDeleted);
