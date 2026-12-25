using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Sa.HybridFileStorage.Domain;
using System.Diagnostics.CodeAnalysis;

namespace Sa.HybridFileStorage;

/// <summary>Registers singleton providers in declaration order, including under protected facades.</summary>
public static class StorageRegistrationExtensions
{
    private static int s_optionsSequence;

    /// <summary>Creates a singleton provider with constructor dependencies supplied by DI.</summary>
    public static IServiceCollection AddSaFileStorage<
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TStorage>(
        this IServiceCollection services) where TStorage : class, IFileStorage
        => services.AddSaFileStorage(static sp => ActivatorUtilities.CreateInstance<TStorage>(sp));

    /// <summary>Registers a factory creating a new singleton provider owned by DI.</summary>
    public static IServiceCollection AddSaFileStorage(
        this IServiceCollection services, Func<IServiceProvider, IFileStorage> factory)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(factory);
        services.AddSingleton(factory);
        PrivateStorage.ProtectIfNeeded(services);
        return services;
    }

    /// <summary>Checks whether a storage key is taken, including in protected mode.</summary>
    public static bool IsSaFileStorageRegistered(this IServiceCollection services, string key)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        return services.Any(d => (d.ServiceType == typeof(IFileStorage) || d.ServiceType == typeof(PrivateStorage))
            && Equals(d.ServiceKey, key));
    }

    /// <summary>Registers one singleton by unique key and includes it once in the hybrid chain.</summary>
    public static IServiceCollection AddSaFileStorage(
        this IServiceCollection services, string key, Func<IServiceProvider, IFileStorage> factory)
    {
        ArgumentNullException.ThrowIfNull(factory);
        if (services.IsSaFileStorageRegistered(key))
            throw new InvalidOperationException($"A file storage with key '{key}' is already registered.");

        services.AddKeyedSingleton<IFileStorage>(key, (sp, _) => factory(sp));
        PrivateStorage.AddAlias(services, key);
        return services;
    }

    /// <summary>Injects a distinct named options value as TOptions and resolves remaining arguments from DI.</summary>
    public static IServiceCollection AddSaFileStorage<
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TStorage,
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicParameterlessConstructor)] TOptions>(
        this IServiceCollection services, Action<TOptions> configure)
        where TStorage : class, IFileStorage
        where TOptions : class, new()
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configure);
        string name = $"{typeof(TStorage).FullName}#{Interlocked.Increment(ref s_optionsSequence)}";
        services.AddOptions<TOptions>(name).Configure(configure).ValidateOnStart();
        return services.AddSaFileStorage(sp => ActivatorUtilities.CreateInstance<TStorage>(
            sp, sp.GetRequiredService<IOptionsMonitor<TOptions>>().Get(name)));
    }

    /// <summary>Queues provider and dependency registrations before the hybrid runtime is built.</summary>
    public static IHybridFileStorageConfiguration ConfigureServices(
        this IHybridFileStorageConfiguration configuration, Action<IServiceCollection> configure)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        if (configuration is not HybridStorageBuilder builder)
            throw new NotSupportedException("Service registration requires the AddSaHybridFileStorage builder.");

        builder.ConfigureServices(configure);
        return configuration;
    }

    /// <summary>Creates a singleton provider with constructor dependencies supplied by DI.</summary>
    public static IHybridFileStorageConfiguration AddStorage<
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TStorage>(
        this IHybridFileStorageConfiguration configuration) where TStorage : class, IFileStorage
        => configuration.ConfigureServices(static services => services.AddSaFileStorage<TStorage>());

    /// <summary>Registers a factory creating a new singleton provider owned by DI.</summary>
    public static IHybridFileStorageConfiguration AddStorage(
        this IHybridFileStorageConfiguration configuration, Func<IServiceProvider, IFileStorage> factory)
        => configuration.ConfigureServices(services => services.AddSaFileStorage(factory));

    /// <summary>Registers one singleton by unique key and includes it once in the hybrid chain.</summary>
    public static IHybridFileStorageConfiguration AddStorage(
        this IHybridFileStorageConfiguration configuration, string key, Func<IServiceProvider, IFileStorage> factory)
        => configuration.ConfigureServices(services => services.AddSaFileStorage(key, factory));

    /// <summary>Injects a distinct named options value as TOptions and resolves remaining arguments from DI.</summary>
    public static IHybridFileStorageConfiguration AddStorage<
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TStorage,
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicParameterlessConstructor)] TOptions>(
        this IHybridFileStorageConfiguration configuration, Action<TOptions> configure)
        where TStorage : class, IFileStorage
        where TOptions : class, new()
        => configuration.ConfigureServices(services => services.AddSaFileStorage<TStorage, TOptions>(configure));
}
