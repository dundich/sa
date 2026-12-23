namespace Sa.HybridFileStorage.Domain;

/// <summary>How to handle an existing key on the selected storage.</summary>
public enum FileWriteMode
{
    /// <summary>Replace an existing file subject to provider permissions and folder policy.</summary>
    Overwrite,
    /// <summary>Atomically reject an existing key. Unsupported providers throw before writing.</summary>
    CreateNew,
    /// <summary>Generate a random suffix before the extension once per upload.</summary>
    CreateUnique
}
