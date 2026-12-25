namespace Sa.HybridFileStorage.Providers;

/// <summary>Signals a confirmed destination conflict to Hybrid's skip and rename policies.</summary>
public static class StorageConflict
{
    private static readonly object Collision = new();

    /// <summary>Create an exception only for an existing destination, never for a changed source or an ambiguous write.</summary>
    public static IOException AlreadyExists()
    {
        var error = new IOException("The file already exists.");
        error.Data[Collision] = true;
        return error;
    }

    internal static bool IsCollision(IOException error) => error.Data.Contains(Collision);
}
