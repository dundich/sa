namespace Sa.HybridFileStorage.S3;

/// <summary>Registers providers inside AddSaHybridFileStorage.</summary>
public static class HybridStorageExtensions
{
    /// <summary>Registers the provider at this position in the hybrid chain.</summary>
    public static IHybridFileStorageConfiguration AddSaS3FileStorage(
        this IHybridFileStorageConfiguration configuration,
        Action<IS3FileStorageBuilder>? configure = null)
        => configuration.ConfigureServices(services => services.AddSaS3FileStorage(configure));
}
