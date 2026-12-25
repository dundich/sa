using Microsoft.Extensions.DependencyInjection;
using Sa.HybridFileStorage.Domain;

namespace Sa.HybridFileStorage;

/// <summary>Keep raw providers out of public DI resolution when a facade enforces access.</summary>
internal sealed class PrivateStorage(IFileStorage provider, bool owns) : IDisposable, IAsyncDisposable
{
    private sealed class ProtectedRegistration;

    private IFileStorage Provider { get; } = provider;

    internal static void Protect(IServiceCollection services)
    {
        services.AddSingleton(new ProtectedRegistration());
        HideProviders(services);
    }

    // Provider registrations may also follow AddSaHybridFileStorage.
    internal static void ProtectIfNeeded(IServiceCollection services)
    {
        if (services.Any(static d => d.ServiceType == typeof(ProtectedRegistration)))
            HideProviders(services);
    }

    private static void HideProviders(IServiceCollection services)
    {
        for (int i = 0; i < services.Count; i++)
        {
            var descriptor = services[i];
            if (descriptor.ServiceType != typeof(IFileStorage)) continue;
            if (descriptor.Lifetime != ServiceLifetime.Singleton)
                throw new InvalidOperationException("Hybrid storage requires singleton providers.");
            services[i] = descriptor.IsKeyedService
                ? ServiceDescriptor.KeyedSingleton<PrivateStorage>(descriptor.ServiceKey, (sp, _) => Create(sp, descriptor))
                : ServiceDescriptor.Singleton<PrivateStorage>(sp => Create(sp, descriptor));
        }
    }

    private static PrivateStorage Create(IServiceProvider sp, ServiceDescriptor descriptor)
    {
        if (descriptor.IsKeyedService)
        {
            if (descriptor.KeyedImplementationInstance is IFileStorage instance) return new(instance, false);
            var provider = descriptor.KeyedImplementationFactory?.Invoke(sp, descriptor.ServiceKey)
                ?? ActivatorUtilities.CreateInstance(sp, descriptor.KeyedImplementationType ?? throw new InvalidOperationException("Missing keyed implementation type."));
            return new((IFileStorage)provider, true);
        }
        if (descriptor.ImplementationInstance is IFileStorage existing) return new(existing, false);
        var value = descriptor.ImplementationFactory?.Invoke(sp)
            ?? ActivatorUtilities.CreateInstance(sp, descriptor.ImplementationType ?? throw new InvalidOperationException("Missing implementation type."));
        // Unkeyed aliases borrow their provider from the keyed registration.
        return new((IFileStorage)value, descriptor.ImplementationFactory?.Target is not Alias);
    }

    internal static IEnumerable<IFileStorage> Resolve(IServiceProvider sp, bool restricted)
        => restricted
            ? sp.GetServices<PrivateStorage>().Select(static p => p.Provider)
            : sp.GetServices<IFileStorage>().Select(static p => p is BorrowedStorage alias ? alias.Provider : p);

    internal static void AddAlias(IServiceCollection services, string key)
    {
        services.AddSingleton<IFileStorage>(new Alias(key).Get);
        ProtectIfNeeded(services);
    }

    private sealed class Alias(string key)
    {
        public IFileStorage Get(IServiceProvider sp)
        {
            if (sp.GetKeyedService<PrivateStorage>(key) is { } hidden) return hidden.Provider;
            var storage = sp.GetRequiredKeyedService<IFileStorage>(key);
            return storage is IDisposable or IAsyncDisposable ? new BorrowedStorage(storage) : storage;
        }
    }

    public void Dispose()
    {
        if (owns && Provider is IDisposable disposable) disposable.Dispose();
    }

    public ValueTask DisposeAsync()
    {
        if (owns && Provider is IAsyncDisposable asyncDisposable) return asyncDisposable.DisposeAsync();
        Dispose();
        return ValueTask.CompletedTask;
    }
}
