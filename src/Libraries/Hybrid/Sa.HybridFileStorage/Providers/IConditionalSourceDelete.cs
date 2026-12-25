namespace Sa.HybridFileStorage.Providers;

/// <summary>Two-step access moves. The guarded transfer only copies and Hybrid authorizes deletion separately.</summary>
public interface IConditionalSourceDelete
{
    /// <summary>Delete only the original version identified by expected. Throw if it changed or deletion fails.</summary>
    Task DeleteOriginalAsync(FileId source, FileMetadata expected, CancellationToken ct);
}
