namespace Sa.HybridFileStorage.FileSystem;

/// <summary>Registers providers inside AddSaHybridFileStorage.</summary>
public static class HybridStorageExtensions
{
    /// <summary>Registers the provider at this position in the hybrid chain.</summary>
    public static IHybridFileStorageConfiguration AddSaFileSystemFileStorage(
        this IHybridFileStorageConfiguration configuration,
        string name,
        Action<IFileSystemStorageBuilder>? configure = null)
        => configuration.ConfigureServices(services => services.AddSaFileSystemFileStorage(name, configure));
}
