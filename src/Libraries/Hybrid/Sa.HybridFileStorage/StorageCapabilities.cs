namespace Sa.HybridFileStorage;

/// <summary>Operations available on this particular storage after applying its read-only policy.</summary>
[Flags]
public enum StorageCapabilities
{
    /// <summary>No supported operations.</summary>
    None = 0,
    /// <summary>Read file content.</summary>
    Read = 1,
    /// <summary>Upload file content.</summary>
    Write = 2,
    /// <summary>Remove a key.</summary>
    Delete = 4,
    /// <summary>Atomically refuse an existing key.</summary>
    CreateNew = 8,
    /// <summary>Read a byte range directly.</summary>
    RangeRead = 16,
    /// <summary>Copy within a provider without streaming through the application.</summary>
    NativeCopy = 32,
    /// <summary>Issue a temporary download URL.</summary>
    SignedUrl = 64,
    /// <summary>List keys.</summary>
    List = 128,
    /// <summary>Look up metadata.</summary>
    Metadata = 256
}
